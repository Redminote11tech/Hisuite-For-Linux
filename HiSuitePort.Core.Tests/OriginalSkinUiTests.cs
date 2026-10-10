using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.Interactivity;
using HiSuitePort.App;
using HiSuitePort.App.DuiLib;

namespace HiSuitePort.Core.Tests;

public sealed class OriginalSkinUiTests
{
    [Fact]
    public void OriginalPagesMeasureAndDisconnectedUpdateCannotBeginFirmwareWork()
    {
        HiSuitePort.App.App.RenderSkinPath = "/tmp/hisuite-test-no-device.png";
        AppBuilder.Configure<HiSuitePort.App.App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
        var skin = Path.Combine(AppContext.BaseDirectory, "Assets", "skin", "hisuite");
        var home = new DuiRenderer(skin);
        home.LoadDocument("home.xml");
        MainWindow.ConfigureHomeActions(home);
        Assert.Equal(2, home.Groups["upload"].Count);
        Assert.All(home.Groups["upload"], control => Assert.True(control.IsEnabled));
        Assert.All(home.Groups["repair"], control => Assert.False(control.IsEnabled));
        var animated = new DuiAnimatedImage(Path.Combine(skin, "loading.gif"));
        Assert.True(animated.FrameCount > 1, "The original loading asset must decode as an animation.");
        foreach (Control page in new Control[] { new ContactsView(), new MessagesView(), new MediaView(Media.Images), new MediaView(Media.Video), new ContactDialog(null), new DeviceInfoView(), new FilesView(), new AppsView() })
        {
            page.Measure(new Size(1000, 588));
            page.Arrange(new Rect(0, 0, 1000, 588));
            Assert.True(double.IsFinite(page.DesiredSize.Height));
        }
        var device = new DeviceInfoView();
        Assert.Equal("contacts", device.SelectedModule);
        device.OpenModule("messages"); device.Refresh();
        Assert.Equal("messages", device.SelectedModule); // Refreshing device metadata must preserve navigation.
        device.OpenModule("files"); device.OpenModule("contacts");
        Assert.Throws<ArgumentException>(() => device.OpenModule("unknown"));
        Assert.Equal("contacts", device.SelectedModule);
        foreach (string key in new[] { "contacts", "messages", "apps" })
        {
            device.PreviewModule(key); device.Measure(new Size(1000, 588)); device.Arrange(new Rect(0, 0, 1000, 588));
        }
        foreach (Window dialog in new Window[] { new SettingsDialog(), new AboutDialog(), new BackupDialog(), new RestoreDialog(), new BackupPasswordDialog(false), new BackupPasswordDialog(true) })
        {
            Assert.True(dialog.Content is Control);
            var content = (Control)dialog.Content!;
            content.Measure(new Size(dialog.Width, dialog.Height));
            content.Arrange(new Rect(0, 0, dialog.Width, dialog.Height));
            Assert.True(double.IsFinite(content.DesiredSize.Height));
            Assert.DoesNotContain(Descendants(content).OfType<TextBox>(), t => t.Watermark == "http://127.0.0.1:7777");
            if (dialog is AboutDialog)
                Assert.Contains(Descendants(content).OfType<TextBlock>(), t => t.Text == "Made by RedmiNote11Tech");
            if (dialog is BackupDialog backupWindow) Assert.False(backupWindow.CanStart);
            if (dialog is RestoreDialog restore) Assert.False(restore.CanStart);
        }
        var progress = new DuiProgress(skin, "rom_progress_bk.png", "1,1,20,6", "3,3,3,3",
            "rom_progress_value.png", "1,1,20,6", "3,3,3,3");
        // The old renderer returned infinity during the original dialog's Auto-column measurement.
        progress.Measure(new Size(double.PositiveInfinity, 16));
        Assert.True(double.IsFinite(progress.DesiredSize.Width));
        progress.Arrange(new Rect(0, 0, 200, 16));
        progress.Value = 55;
        Assert.False(progress.IsArrangeValid);

        foreach (string state in new[] { "offer", "switch", "rollback", "progress", "custom", "custom-advanced", "local" })
        {
            var view = new UpdateView();
            view.Preview(state);
            view.Measure(new Size(1000, 588));
            view.Arrange(new Rect(0, 0, 1000, 588));
            Assert.True(double.IsFinite(view.DesiredSize.Height));
            if (state == "local")
            {
                var save = Descendants(view).OfType<Button>().Single(b => Descendants(b).OfType<TextBlock>().Any(t => t.Text == "Save base.UPDATE.APP…"));
                Assert.False(save.IsEnabled);
                Descendants(view).OfType<TextBox>().Single(t => t.Watermark!.StartsWith("Exact base version")).Text = "NOH-LGRP1-CHN 104.2.0.196";
                Descendants(view).OfType<TextBox>().Single(t => t.Watermark!.StartsWith("Huawei CDN")).Text = "https://update.dbankcdn.com/full/";
                Dispatcher.UIThread.RunJobs(); // TextBox.TextChanged is dispatched asynchronously.
                Assert.True(save.IsEnabled);
            }
            if (state is "custom" or "custom-advanced")
            {
                var authorize = Descendants(view).OfType<Button>().Single(b => Descendants(b).OfType<TextBlock>().Any(t => t.Text == "Check authorization"));
                Assert.Equal(state == "custom-advanced", authorize.IsEnabled);
                Assert.Equal(state == "custom", Descendants(authorize).Single(c => c.Tag as string == "disabled9").IsVisible);
                Assert.Equal(state == "custom-advanced", Descendants(view).OfType<Expander>().Single().IsExpanded);
            }
        }
        var disconnected = new UpdateView();
        var check = Descendants(disconnected).OfType<Button>()
            .Single(b => Descendants(b).OfType<TextBlock>().Any(t => t.Text == "Check for updates"));
        check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains(Descendants(disconnected).OfType<TextBlock>(),
            t => t.Text == "Connect your phone before checking for updates.");
        Assert.False(ConnectionManager.Instance.IsConnected);
        var connect = new ConnectView();
        connect.Measure(new Size(1000, 588));
        connect.Arrange(new Rect(0, 0, 1000, 588));
        var code = Descendants(connect).OfType<TextBox>().Single(t => t.MaxLength == 8);
        Assert.Equal('\0', code.PasswordChar);
        code.Text = "12345678"; Dispatcher.UIThread.RunJobs();
        var submit = Descendants(connect).OfType<Button>().Single(b => Descendants(b).OfType<TextBlock>().Any(t => t.Text == "connect"));
        Assert.False(submit.IsEnabled); // A valid-looking code cannot connect an unprepared device.
        connect.PreviewConnecting(); connect.Measure(new Size(1000, 588)); connect.Arrange(new Rect(0, 0, 1000, 588));
        Assert.Contains(Descendants(connect).OfType<DuiProgress>(), p => p.Value == 33);
        var backup = new BackupDialog();
        Assert.All(Descendants((Control)backup.Content!).OfType<CheckBox>(), checkbox => Assert.False(checkbox.IsEnabled));
        backup.Preview("result");
        var backupContent = (Control)backup.Content!;
        backupContent.Measure(new Size(700, 560)); backupContent.Arrange(new Rect(0, 0, 700, 560));
        Assert.Contains(Descendants(backupContent).OfType<TextBlock>(), t => t.Text == "Backup completed and verified" && t.Bounds.Height > 0);
        var restoreResult = new RestoreDialog();
        restoreResult.Preview("result");
        var restoreContent = (Control)restoreResult.Content!;
        restoreContent.Measure(new Size(700, 560)); restoreContent.Arrange(new Rect(0, 0, 700, 560));
        Assert.Contains(Descendants(restoreContent).OfType<TextBlock>(), t => t.Text == "Restore completed" && t.Bounds.Height > 0);
        Assert.Contains(Descendants(restoreContent).OfType<TextBlock>(), t => t.Text == "Close" && t.Bounds.Height > 0);
        var visibility = new DuiRenderer(skin);
        var collapse = visibility.BuildElement(new System.Xml.Linq.XElement("VerticalLayout",
            new System.Xml.Linq.XElement("Control", new System.Xml.Linq.XAttribute("name", "large_page"), new System.Xml.Linq.XAttribute("height", "300")),
            new System.Xml.Linq.XElement("Control", new System.Xml.Linq.XAttribute("name", "footer"), new System.Xml.Linq.XAttribute("height", "32"))));
        collapse.Measure(new Size(700, 560)); collapse.Arrange(new Rect(0, 0, 700, 560));
        double footerBefore = visibility.Named["footer"].Bounds.Y;
        visibility.Named["large_page"].IsVisible = false;
        collapse.Measure(new Size(700, 560)); collapse.Arrange(new Rect(0, 0, 700, 560));
        Assert.Equal(300, footerBefore - visibility.Named["footer"].Bounds.Y);
        visibility.Named["large_page"].IsVisible = true;
        collapse.Measure(new Size(700, 560)); collapse.Arrange(new Rect(0, 0, 700, 560));
        Assert.Equal(footerBefore, visibility.Named["footer"].Bounds.Y);
    }

    private static IEnumerable<Control> Descendants(Control c)
    {
        yield return c;
        IEnumerable<Control> children = c switch
        {
            Panel p => p.Children,
            Border b when b.Child != null => new[] { b.Child },
            ContentControl cc when cc.Content is Control content => new[] { content },
            Decorator d when d.Child != null => new[] { d.Child },
            _ => Array.Empty<Control>()
        };
        foreach (var child in children)
            foreach (var item in Descendants(child)) yield return item;
    }
}
