using Avalonia.Controls;
using Avalonia.Media;
using HiSuitePort.App.DuiLib;
using HiSuitePort.Core;
using System.Xml.Linq;

namespace HiSuitePort.App;

/// <summary>Inline editor from contact.xml and its shipped field components.</summary>
public sealed class ContactDialog : UserControl
{
    private readonly DuiRenderer _r = new(SkinPages.Root);
    private readonly TaskCompletionSource<NewContact?> _completion = new();
    private readonly TextBox _given;
    private readonly TextBox _family;
    private readonly TextBox _phones;
    private readonly TextBox _emails;
    private readonly TextBox _org;
    private readonly TextBox _note;
    public Task<NewContact?> Completion => _completion.Task;
    public void Cancel() => _completion.TrySetResult(null);

    public ContactDialog(ContactEntry? existing)
    {
        _r.LoadDocument("contact.xml"); // initialize fonts, language and original templates
        Content = _r.BuildElement(new XElement(_r.NamedXml["contact_edit_main_vlayout"]));
        _given = (TextBox)_r.Named["contact_edit_name_edt"];
        _org = (TextBox)_r.Named["contact_edit_company_edt"];
        _given.Foreground = _org.Foreground = Brushes.Black;
        _given.Watermark = "Given name"; _org.Watermark = "Company";
        _given.Text = existing?.GivenName ?? ""; _org.Text = existing?.Organisation ?? "";
        var fields = new StackPanel();
        _family = Field("Family name", existing?.FamilyName);
        _phones = Field("Mobile", existing == null ? "" : string.Join(", ", existing.Phones));
        _emails = Field("Email", existing == null ? "" : string.Join(", ", existing.Emails));
        _note = Field("Note", existing?.Note);
        DuiRenderer.Fill(_r.Named["contact_edit_vlayout"], new ScrollViewer { Content = fields });
        foreach (string name in new[] { "contact_edit_add_other_btn", "contact_edit_account", "contact_edit_company_check" })
            if (_r.Named.TryGetValue(name, out var control)) { control.IsEnabled = false; ToolTip.SetTip(control, "Not implemented yet."); }
        _r.Clicked += (name, _) =>
        {
            if (name == "contact_eidt_cancel") Cancel();
            else if (name == "contact_edit_ok")
                _completion.TrySetResult(new NewContact(_given.Text?.Trim() ?? "", _family.Text?.Trim() ?? "",
                    Split(_phones.Text), Split(_emails.Text), EmptyToNull(_org.Text), EmptyToNull(_note.Text), existing?.OriginalData));
        };
        TextBox Field(string label, string? value)
        {
            var renderer = new DuiRenderer(SkinPages.Root);
            var field = renderer.LoadDocument("contact_edit_phone_component.xml", root =>
            {
                var type = root.Descendants().First(e => (string?)e.Attribute("name") == "contact_edit_phonetype_btn");
                type.Attribute("textid")?.Remove(); type.SetAttributeValue("text", label); type.SetAttributeValue("normalimage", ""); type.SetAttributeValue("enabled", "false");
                foreach (var button in root.Descendants().Where(e => ((string?)e.Attribute("name"))?.Contains("_delete_btn") == true)) button.SetAttributeValue("visible", "false");
            });
            var edit = (TextBox)renderer.Named["contact_edit_phone_edt"];
            edit.Text = value ?? "";
            edit.Watermark = label is "Mobile" or "Email" ? "Separate multiple values with commas" : label;
            fields.Children.Add(field); return edit;
        }
    }
    private static string[] Split(string? value) => (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static string? EmptyToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
