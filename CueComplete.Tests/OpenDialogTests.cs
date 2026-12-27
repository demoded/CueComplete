using Terminal.Gui;
using Xunit;
using CueComplete;

namespace CueComplete.Tests;

[Collection("TerminalGui")]
public class OpenDialogTests
{
    private static IEnumerable<View> EnumerateViews(View root)
    {
        yield return root;
        foreach (var sub in root.Subviews)
        {
            foreach (var child in EnumerateViews(sub))
            {
                yield return child;
            }
        }
    }

    [Fact]
    public void CreateDirectoryOpenDialog_SelectFolderButton_ClosesAndReturnsDirectory()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"CueComplete_OpenDlg_{Guid.NewGuid():N}");
        var subDir = Path.Combine(tempRoot, "AlbumFolder");
        Directory.CreateDirectory(subDir);

        Application.Init(new FakeDriver());
        try
        {
            var dialog = Program.CreateDirectoryOpenDialog(tempRoot);
            var openButton = EnumerateViews(dialog).OfType<Button>().FirstOrDefault(b => b.IsDefault);
            Assert.NotNull(openButton);
            Assert.Equal("Select folder", openButton!.Text.ToString());
            dialog.LayoutSubviews();

            bool ran = false;
            bool timedOut = false;
            Application.MainLoop.AddIdle(() =>
            {
                if (ran) return false;
                ran = true;
                openButton.OnClicked();
                return false;
            });
            Application.MainLoop.AddTimeout(TimeSpan.FromSeconds(2), _ =>
            {
                timedOut = true;
                Application.RequestStop(dialog);
                return false;
            });

            Application.Run(dialog);

            Assert.False(timedOut, "Select folder button did NOT close DirectoryOpenDialog.");
            Assert.True(dialog.Confirmed);
            Assert.False(dialog.Canceled);
            Assert.Equal(Path.GetFullPath(tempRoot), Program.ResolveSelectedDirectory(dialog));
        }
        finally
        {
            Application.Shutdown();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void CreateDirectoryOpenDialog_SelectFolderWithSubdirName_ReturnsSubdirectory()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"CueComplete_OpenDlg_{Guid.NewGuid():N}");
        var subDir = Path.Combine(tempRoot, "AlbumFolder");
        Directory.CreateDirectory(subDir);

        Application.Init(new FakeDriver());
        try
        {
            var dialog = Program.CreateDirectoryOpenDialog(tempRoot);
            var views = EnumerateViews(dialog).ToList();
            var openButton = views.OfType<Button>().First(b => b.IsDefault);
            TextField? nameEntry = null;
            for (int i = 0; i < views.Count - 1; i++)
            {
                if (views[i] is Label label &&
                    label.Text.ToString()!.StartsWith("Open", StringComparison.OrdinalIgnoreCase) &&
                    views[i + 1] is TextField tf)
                {
                    nameEntry = tf;
                    break;
                }
            }
            Assert.NotNull(nameEntry);
            nameEntry!.Text = "AlbumFolder";
            dialog.LayoutSubviews();

            bool ran = false;
            Application.MainLoop.AddIdle(() =>
            {
                if (ran) return false;
                ran = true;
                openButton.OnClicked();
                return false;
            });
            Application.MainLoop.AddTimeout(TimeSpan.FromSeconds(2), _ =>
            {
                Application.RequestStop(dialog);
                return false;
            });

            Application.Run(dialog);

            Assert.True(dialog.Confirmed);
            Assert.Equal(Path.GetFullPath(subDir), Program.ResolveSelectedDirectory(dialog));
        }
        finally
        {
            Application.Shutdown();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void CreateDirectoryOpenDialog_CancelButton_ClosesAndReturnsNull()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"CueComplete_OpenDlg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        Application.Init(new FakeDriver());
        try
        {
            var dialog = Program.CreateDirectoryOpenDialog(tempRoot);
            var cancelButton = EnumerateViews(dialog).OfType<Button>().First(b => !b.IsDefault);
            dialog.LayoutSubviews();

            bool ran = false;
            Application.MainLoop.AddIdle(() =>
            {
                if (ran) return false;
                ran = true;
                cancelButton.OnClicked();
                return false;
            });
            Application.MainLoop.AddTimeout(TimeSpan.FromSeconds(2), _ =>
            {
                Application.RequestStop(dialog);
                return false;
            });

            Application.Run(dialog);

            Assert.False(dialog.Confirmed);
            Assert.True(dialog.Canceled);
            Assert.Null(Program.ResolveSelectedDirectory(dialog));
        }
        finally
        {
            Application.Shutdown();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void CreateDirectoryOpenDialog_EnterKey_TriggersSelectFolderByDefault()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"CueComplete_OpenDlg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        Application.Init(new FakeDriver());
        try
        {
            var dialog = Program.CreateDirectoryOpenDialog(tempRoot);
            dialog.LayoutSubviews();

            var views = EnumerateViews(dialog).ToList();
            string focused = string.Join(", ", views.Where(v => v.HasFocus).Select(v => $"{v.GetType().Name}('{v.Text}')"));
            bool ran = false;
            bool timedOut = false;
            Application.MainLoop.AddIdle(() =>
            {
                if (ran) return false;
                ran = true;
                focused = string.Join(", ", views.Where(v => v.HasFocus).Select(v => $"{v.GetType().Name}('{v.Text}')"));
                dialog.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers()));
                return false;
            });
            Application.MainLoop.AddTimeout(TimeSpan.FromSeconds(2), _ =>
            {
                timedOut = true;
                Application.RequestStop(dialog);
                return false;
            });

            Application.Run(dialog);

            Assert.False(timedOut, $"Enter did NOT trigger Select folder! Focused: [{focused}]");
            Assert.True(dialog.Confirmed);
            Assert.Equal(Path.GetFullPath(tempRoot), Program.ResolveSelectedDirectory(dialog));
        }
        finally
        {
            Application.Shutdown();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void CreateDirectoryOpenDialog_ArrowRightAndLeft_NavigateFoldersAndEnterSelects()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"CueComplete_OpenDlg_{Guid.NewGuid():N}");
        var subDir = Path.Combine(tempRoot, "AlbumFolder");
        Directory.CreateDirectory(subDir);

        Application.Init(new FakeDriver());
        try
        {
            var dialog = Program.CreateDirectoryOpenDialog(tempRoot);
            dialog.LayoutSubviews();

            bool ran = false;
            bool timedOut = false;
            string? enteredDir = null;
            string? backDir = null;

            Application.MainLoop.AddIdle(() =>
            {
                if (ran) return false;
                ran = true;

                // Row 0 is ".." and row 1 is "AlbumFolder"
                dialog.ProcessKey(new KeyEvent(Key.CursorDown, new KeyModifiers()));
                dialog.ProcessKey(new KeyEvent(Key.CursorRight, new KeyModifiers()));
                enteredDir = dialog.DirectoryPath.ToString();

                dialog.ProcessKey(new KeyEvent(Key.CursorLeft, new KeyModifiers()));
                backDir = dialog.DirectoryPath.ToString();

                dialog.ProcessKey(new KeyEvent(Key.CursorDown, new KeyModifiers()));
                dialog.ProcessKey(new KeyEvent(Key.CursorRight, new KeyModifiers()));
                dialog.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers()));
                return false;
            });
            Application.MainLoop.AddTimeout(TimeSpan.FromSeconds(2), _ =>
            {
                timedOut = true;
                Application.RequestStop(dialog);
                return false;
            });

            Application.Run(dialog);

            Assert.False(timedOut, "Enter did NOT close dialog after arrow navigation!");
            Assert.Equal(Path.GetFullPath(subDir), enteredDir);
            Assert.Equal(Path.GetFullPath(tempRoot), backDir);
            Assert.True(dialog.Confirmed);
            Assert.Equal(Path.GetFullPath(subDir), Program.ResolveSelectedDirectory(dialog));
        }
        finally
        {
            Application.Shutdown();
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }
}
