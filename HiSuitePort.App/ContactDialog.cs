using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HiSuitePort.Core;

namespace HiSuitePort.App;

/// <summary>Add/Edit contact dialog — fields map to the d1 contact message
/// (name y5, phones a6, emails q1, organisation n4, note).</summary>
public sealed class ContactDialog : Window
{
    private readonly TextBox _given = new() { Watermark = "Given name" };
    private readonly TextBox _family = new() { Watermark = "Family name" };
    private readonly TextBox _phones = new() { Watermark = "Phone numbers, comma-separated" };
    private readonly TextBox _emails = new() { Watermark = "Emails, comma-separated" };
    private readonly TextBox _org = new() { Watermark = "Organisation (optional)" };
    private readonly TextBox _note = new() { Watermark = "Note (optional)" };

    public NewContact? Result { get; private set; }

    public ContactDialog(ContactEntry? existing)
    {
        Title = existing == null ? "Add contact" : $"Edit contact {existing.Id}";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        if (existing != null)
        {
            _given.Text = existing.GivenName;
            _family.Text = existing.FamilyName;
            _org.Text = existing.Organisation;
            _note.Text = existing.Note;
            _phones.Text = string.Join(", ", existing.Phones);
            _emails.Text = string.Join(", ", existing.Emails);
        }
        var ok = new Button { Content = "Save", Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel" };
        ok.Click += (_, _) =>
        {
            Result = new NewContact(_given.Text?.Trim() ?? "", _family.Text?.Trim() ?? "",
                Split(_phones.Text), Split(_emails.Text),
                NullIfEmpty(_org.Text), NullIfEmpty(_note.Text), existing?.OriginalData);
            Close();
        };
        cancel.Click += (_, _) => Close();

        Content = new StackPanel
        {
            Margin = new(16),
            Spacing = 8,
            Children =
            {
                _given, _family, _phones, _emails, _org, _note,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { cancel, ok } },
            }
        };
    }

    private static string[] Split(string? text) =>
        (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string? NullIfEmpty(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null : s!.Trim();
}
