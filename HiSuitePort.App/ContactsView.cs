using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;

namespace HiSuitePort.App;

/// <summary>Contacts — rendered from the ORIGINAL contact.xml skin: the skin's
/// own search edit and list area are the functional controls; the right pane
/// (contact_switch) carries the action bar.</summary>
public sealed class ContactsView : ListPage
{
    private readonly DuiRenderer _r = new(SkinPages.Root);
    private List<ContactEntry> _all = new();
    private readonly HashSet<long> _selected = new();
    private readonly Button _refresh = new() { Content = "Refresh", Classes = { "primary" } };
    private readonly Button _delete = new() { Content = "Delete selected" };
    private readonly Button _add = new() { Content = "Add contact" };
    private readonly Button _edit = new() { Content = "Edit selected" };
    private List<ContactEntry> _byRow = new();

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

        var skin = _r.LoadDocument("contact.xml");
        Search = (TextBox)_r.Named["contact_search_edit"];
        Search.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) ApplyFilter(); };
        DuiRenderer.Fill(_r.Named["contactList"], new ScrollViewer { Content = Rows });
        var details = new StackPanel { Spacing = 12, Margin = new(24), Children =
        {
            new TextBlock { Text = "Contacts", Classes = { "h1" } },
            new WrapPanel { Children = { _add, _edit } }, StatusBlock,
        } };
        DuiRenderer.Fill(_r.Named["contact_switch"], details);
        _r.Clicked += async (name, _) =>
        {
            if (name == "contact_fresh_btn") await Load();
            else if (name == "contact_delete_btn") await DeleteSelected();
        };
        foreach (string name in new[] { "contact_import_btn", "contact_export_btn" })
            _r.Named[name].IsVisible = false; // Unimplemented actions must not look usable.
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
        Content = new Grid { Children = { skin, spinner } };
        AttachedToVisualTree += async (_, _) =>
        {
            if (ConnectionManager.Instance.IsConnected && LoadedConnectionVersion != CurrentVersion) await Load();
        };
    }

    private Control? LoadingGif => _r.Named.GetValueOrDefault("contact_loading_label");

    private async System.Threading.Tasks.Task AddOrEdit(ContactEntry? existing)
    {
        int version = existing == null ? CurrentVersion : LoadedConnectionVersion ?? -1;
        if (!IsCurrent(version)) { Status("Refresh contacts for the connected phone first."); return; }
        var dlg = new ContactDialog(existing);
        await dlg.ShowDialog((Window)VisualRoot!);
        if (dlg.Result == null) return;
        try
        {
            if (existing == null)
            {
                long id = await ConnectionManager.Instance.AddContactAsync(dlg.Result, version);
                Status($"contact added (id {id})");
            }
            else
            {
                await ConnectionManager.Instance.ModifyContactAsync(existing.Id, dlg.Result, version);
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
            var cb = new CheckBox { IsChecked = _selected.Contains(c.Id) };
            cb.IsCheckedChanged += (_, _) =>
            {
                if (cb.IsChecked == true) _selected.Add(c.Id);
                else _selected.Remove(c.Id);
                if (_r.Named.GetValueOrDefault("contact_selectcount") is TextBlock count) count.Text = $"{_selected.Count} selected";
            };
            Rows.Children.Add(Row(
                cb,
                new StackPanel { Spacing = 4, Children = { Cell(c.DisplayName, 230, bold: true),
                    Cell(string.Join(", ", c.Phones), 230) } }));
        }
    }

    protected override void ResetDeviceData()
    {
        _all.Clear();
        _selected.Clear();
    }

    protected override void ApplyFilter() => Render();
}
