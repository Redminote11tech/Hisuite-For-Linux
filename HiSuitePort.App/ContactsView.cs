using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;
using System.Xml.Linq;

namespace HiSuitePort.App;

/// <summary>Contacts — rendered from the ORIGINAL contact.xml skin: the skin's
/// own search edit and list area are the functional controls; the right pane
/// (contact_switch) displays the original detail template.</summary>
public sealed class ContactsView : ListPage
{
    private readonly DuiRenderer _r = new(SkinPages.Root);
    private List<ContactEntry> _all = new();
    private readonly HashSet<long> _selected = new();
    private readonly Button _refresh = new() { Content = "Refresh", Classes = { "primary" } };
    private readonly Button _delete = new() { Content = "Delete selected" };
    private readonly Button _add = new() { Content = "Add contact" };
    private readonly Button _edit = new() { Content = "Edit selected" };
    private ContactDialog? _editor;

    public ContactsView()
    {
        _refresh.Click += async (_, _) => await Load();
        _delete.Click += async (_, _) => await DeleteSelected();
        _add.Click += async (_, _) => await AddOrEdit(null);
        _edit.Click += async (_, _) =>
        {
            var sel = _all.Where(c => _selected.Contains(c.Id)).ToList();
            if (sel.Count == 1) await AddOrEdit(sel[0]);
            else Status("select exactly one contact to edit");
        };

        var skin = _r.LoadDocument("contact.xml", root =>
        {
            // These real stock controls are present inside comments in this skin build.
            foreach (var comment in root.DescendantNodes().OfType<XComment>().ToList())
                if (comment.Value.Contains("name =\"contact_new_btn\"") || comment.Value.Contains("name=\"contact_edit_btn\""))
                    comment.ReplaceWith(XElement.Parse("<HorizontalLayout>" + comment.Value + "</HorizontalLayout>").Elements().ToArray());
        });
        Search = (TextBox)_r.Named["contact_search_edit"];
        Search.Watermark = "Search contacts";
        Search.FontSize = 12;
        Search.BorderThickness = new(0);
        Search.Background = new SolidColorBrush(Color.Parse("#F2F2F2"));
        Search.Padding = new(8, 2, 8, 2);
        Search.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) ApplyFilter(); };
        DuiRenderer.Fill(_r.Named["contactList"], new ScrollViewer { Content = Rows });
        var dock = new DockPanel();
        var status = new Border { Padding = new(12, 4), Child = StatusBlock };
        DockPanel.SetDock(status, Dock.Bottom); dock.Children.Add(status); dock.Children.Add(skin);
        _r.Clicked += async (name, _) =>
        {
            if (name == "contact_fresh_btn") await Load();
            else if (name == "contact_delete_btn") await DeleteSelected();
            else if (name == "contact_new_btn") await AddOrEdit(null);
            else if (name == "contact_edit_btn" && _focused != null) await AddOrEdit(_focused);
        };
        foreach (string name in new[] { "contact_import_btn", "contact_export_btn" })
            { _r.Named[name].IsEnabled = false; ToolTip.SetTip(_r.Named[name], "Not implemented in this Linux build yet."); }
        var spinner = new DuiAnimatedImage(Path.Combine(SkinPages.Root, "loading.gif"))
            { Width = 72, Height = 72, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new(124, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _r.Named["contact_loading_label"] = spinner;
        if (_r.Named.GetValueOrDefault("contact_selectcount") is TextBlock count) count.Text = "0 selected";
        if (_r.Named.GetValueOrDefault("contact_selectall_cb") is CheckBox all)
            all.IsCheckedChanged += (_, _) =>
            {
                _selected.Clear();
                if (all.IsChecked == true) foreach (var contact in _all) _selected.Add(contact.Id);
                Render();
            };
        Content = new Grid { Children = { dock, spinner } };
        AttachedToVisualTree += async (_, _) =>
        {
            if (ConnectionManager.Instance.IsConnected && LoadedConnectionVersion != CurrentVersion) await Load();
        };
    }

    internal void Preview()
    {
        if (App.RenderSkinPath == null) throw new InvalidOperationException("Preview is only available in render mode.");
        _all = Enumerable.Range(1, 7).Select(i => new ContactEntry(i, $"Sample contact {i}",
            new[] { $"+44 7700 90000{i}" }, new[] { $"sample{i}@example.com" }, Organisation: "Example company")).ToList();
        ShowContact(_all[1]); Render(); Status("7 contacts · render preview");
    }

    private Control? LoadingGif => _r.Named.GetValueOrDefault("contact_loading_label");

    private async System.Threading.Tasks.Task AddOrEdit(ContactEntry? existing)
    {
        int version = existing == null ? CurrentVersion : LoadedConnectionVersion ?? -1;
        if (!IsCurrent(version)) { Status("Refresh contacts for the connected phone first."); return; }
        if (_editor != null) return;
        var dlg = new ContactDialog(existing);
        _editor = dlg;
        DuiRenderer.Fill(_r.Named["contact_switch"], dlg);
        var result = await dlg.Completion;
        _editor = null;
        if (IsCurrent(version))
        {
            if (existing != null) ShowContact(existing);
            else DuiRenderer.Fill(_r.Named["contact_switch"], _r.BuildElement(new XElement(_r.NamedXml["contact_switch"].Elements().First())));
        }
        if (result == null || !IsCurrent(version)) return;
        try
        {
            if (existing == null)
            {
                long id = await ConnectionManager.Instance.AddContactAsync(result, version);
                Status($"contact added (id {id})");
            }
            else
            {
                await ConnectionManager.Instance.ModifyContactAsync(existing.Id, result, version);
                Status($"contact {existing.Id} updated");
            }
            if (IsCurrent(version)) await Load();
        }
        catch (Exception e) { Status($"failed: {e.Message}"); }
    }

    private async System.Threading.Tasks.Task Load()
    {
        if (!_refresh.IsEnabled) return;
        int version = CurrentVersion;
        Status("Loading contacts…");
        _refresh.IsEnabled = false;
        if (LoadingGif != null) LoadingGif.IsVisible = true;
        try
        {
            var contacts = await ConnectionManager.Instance.GetContactsAsync();
            if (!IsCurrent(version)) return;
            _all = contacts;
            if (_focused != null)
            {
                var updated = contacts.FirstOrDefault(c => c.Id == _focused.Id);
                if (updated != null && _editor == null) ShowContact(updated);
                else if (updated == null && _editor == null)
                {
                    _focused = null;
                    DuiRenderer.Fill(_r.Named["contact_switch"], _r.BuildElement(new XElement(_r.NamedXml["contact_switch"].Elements().First())));
                }
            }
            LoadedConnectionVersion = version;
            _selected.Clear();
            Status($"{_all.Count} contacts");
            Render();
        }
        catch (Exception e) { Status($"failed: {e.Message}"); }
        finally
        {
            _refresh.IsEnabled = true;
            if (LoadingGif != null) LoadingGif.IsVisible = false;
        }
    }

    private async System.Threading.Tasks.Task DeleteSelected()
    {
        if (_selected.Count == 0) { Status("nothing selected"); return; }
        int version = LoadedConnectionVersion ?? -1;
        var ids = _selected.ToList();
        try
        {
            await ConnectionManager.Instance.DeleteContactsAsync(ids, version);
            Status($"deleted {ids.Count} contact(s)");
            if (IsCurrent(version)) await Load();
        }
        catch (Exception e) { Status($"delete failed: {e.Message}"); }
    }

    private void Render()
    {
        Rows.Children.Clear();
        string filter = Search.Text?.Trim() ?? "";
        foreach (var c in _all)
        {
            if (filter.Length > 0 &&
                !(c.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                  c.Phones.Any(p => p.Contains(filter, StringComparison.OrdinalIgnoreCase))))
                continue;
            var rowRenderer = new DuiRenderer(SkinPages.Root);
            var row = rowRenderer.LoadDocument("contact_list_item.xml");
            if (rowRenderer.Named["contact_list_item_labelName"] is TextBlock name) name.Text = c.DisplayName;
            if (rowRenderer.Named["contact_list_item_labelNum"] is TextBlock number) number.Text = string.Join(", ", c.Phones);
            var cb = (CheckBox)rowRenderer.Named["contact_sel_checkbox"];
            cb.IsChecked = _selected.Contains(c.Id);
            cb.IsCheckedChanged += (_, _) =>
            {
                if (cb.IsChecked == true) _selected.Add(c.Id); else _selected.Remove(c.Id);
                if (_r.Named.GetValueOrDefault("contact_selectcount") is TextBlock count) count.Text = $"{_selected.Count} selected";
            };
            var selection = new Border { Child = row, Background = _focused?.Id == c.Id ? new SolidColorBrush(Color.Parse("#CCE5FF")) : Brushes.White };
            row.PointerReleased += (_, _) => { ShowContact(c); Render(); };
            Rows.Children.Add(selection);
        }
    }

    private ContactEntry? _focused;
    private void ShowContact(ContactEntry c)
    {
        _focused = c;
        var template = new XElement(_r.NamedXml["contact_detail_main_vlayout"]);
        // The skin uses container coordinates for this floating header, including
        // its 50,45 inset. Avalonia's canvas starts at the inset content origin.
        foreach (var floating in template.Elements().First().Elements().Where(e => (string?)e.Attribute("float") == "true"))
        {
            var coordinates = ((string?)floating.Attribute("pos") ?? "").Split(',');
            if (coordinates.Length == 4)
                floating.SetAttributeValue("pos", $"{int.Parse(coordinates[0]) - 50},{int.Parse(coordinates[1]) - 45},0,0");
        }
        DuiRenderer.Fill(_r.Named["contact_switch"], _r.BuildElement(template));
        if (_r.Named["contact_name"] is TextBlock name) name.Text = c.DisplayName;
        if (_r.Named["contact_company"] is TextBlock company) company.Text = c.Organisation;
        var detail = new StackPanel();
        foreach (var (label, value) in c.Phones.Select(p => ("Mobile", p)).Concat(c.Emails.Select(e => ("Email", e)))
            .Concat(string.IsNullOrEmpty(c.Note) ? [] : new[] { ("Note", c.Note) }))
        {
            var itemRenderer = new DuiRenderer(SkinPages.Root);
            var item = itemRenderer.LoadDocument("contact_detail_item.xml");
            if (itemRenderer.Named["contact_phone_val"] is TextBlock val) val.Text = value;
            if (itemRenderer.Named["contact_phone_item"] is TextBlock type) type.Text = label;
            detail.Children.Add(item);
        }
        DuiRenderer.Fill(_r.Named["contact_detail_vlayout"], detail);
    }

    protected override void ResetDeviceData()
    {
        _editor?.Cancel();
        _all.Clear();
        _selected.Clear(); _focused = null;
        if (_r.NamedXml.TryGetValue("contact_switch", out var pages))
            DuiRenderer.Fill(_r.Named["contact_switch"], _r.BuildElement(new XElement(pages.Elements().First())));
    }

    protected override void ApplyFilter() => Render();
}
