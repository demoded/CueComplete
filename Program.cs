using Terminal.Gui;
using CueComplete.Core;
using CueComplete.UI;
using DotNetEnv;

namespace CueComplete;

class Program
{
    static void Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
        {
            var ex = e.ExceptionObject as Exception;
            var message = $"[{DateTime.Now:O}] Unhandled Domain Exception: {ex}\n";
            try { File.AppendAllText("crash.log", message); } catch { }
        };

        TaskScheduler.UnobservedTaskException += (sender, e) =>
        {
            var message = $"[{DateTime.Now:O}] Unobserved Task Exception: {e.Exception}\n";
            try { File.AppendAllText("crash.log", message); } catch { }
            e.SetObserved();
        };

        static bool HandleUiException(Exception ex)
        {
            try
            {
                File.AppendAllText("crash.log", $"[{DateTime.Now:O}] UI Exception: {ex}\n");
            }
            catch { }
            return true;
        }

        // Load .env from user profile
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var envPath = Path.Combine(userProfile, ".env");
        if (File.Exists(envPath))
        {
            Env.Load(envPath);
        }

        var consumerKey = Environment.GetEnvironmentVariable("DISCOGS_CONSUMER_KEY");
        var consumerSecret = Environment.GetEnvironmentVariable("DISCOGS_CONSUMER_SECRET");
        var personalAccessToken = Environment.GetEnvironmentVariable("DISCOGS_PERSONAL_ACCESS_TOKEN");
        var musicBrainzContact = Environment.GetEnvironmentVariable("MUSICBRAINZ_CONTACT");

        var metadataService = new MetadataService(consumerKey, consumerSecret, personalAccessToken, musicBrainzContact);

        try
        {
            Application.Init();

            string? targetDirectory = args.Length > 0 ? args[0] : null;

            if (string.IsNullOrEmpty(targetDirectory))
            {
                var openDialog = CreateDirectoryOpenDialog();

                Application.Run(openDialog, HandleUiException);

                targetDirectory = ResolveSelectedDirectory(openDialog);
                if (string.IsNullOrEmpty(targetDirectory))
                {
                    Application.Shutdown();
                    return;
                }
            }

            if (!Directory.Exists(targetDirectory))
            {
                MessageBox.Query("Error", $"Directory does not exist:\n{targetDirectory}", "OK");
                Application.Shutdown();
                return;
            }

            var cueFiles = Directory.GetFiles(targetDirectory, "*.cue", SearchOption.AllDirectories).ToList();

            if (cueFiles.Count == 0)
            {
                MessageBox.Query("Info", "No .cue files found in the selected directory.", "OK");
                Application.Shutdown();
                return;
            }

            var mainWindow = new MainWindow(cueFiles, metadataService);
            Application.Run(mainWindow, HandleUiException);
            Application.Shutdown();
        }
        catch (Exception ex)
        {
            try { File.AppendAllText("crash.log", $"[{DateTime.Now:O}] Fatal Application Exception: {ex}\n"); } catch { }
            Console.WriteLine("A fatal error occurred. Please check crash.log for details.");
        }
    }

    internal sealed class DirectoryOpenDialog : OpenDialog
    {
        public bool Confirmed { get; private set; }
        public new bool Canceled => !Confirmed;
        public string? SelectedDirectory { get; private set; }

        public DirectoryOpenDialog(string? initialDirectory = null)
            : base(
                "Select Directory",
                "Choose a directory containing .cue files",
                null,
                OpenMode.Directory)
        {
            CanChooseFiles = false;
            CanChooseDirectories = true;
            AllowsMultipleSelection = false;

            if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
            {
                DirectoryPath = initialDirectory;
            }

            var views = EnumerateViews(this).ToList();
            var openButton = views.OfType<Button>().FirstOrDefault(b => b.IsDefault);
            var cancelButton = views.OfType<Button>().FirstOrDefault(b => !b.IsDefault);
            var nameEntry = FindOpenNameTextField(views);
            var dirListView = views.FirstOrDefault(v => v.GetType().Name == "DirListView");

            if (openButton != null)
            {
                openButton.Clicked += () =>
                {
                    var candidate = ResolveCandidateDirectory(nameEntry?.Text?.ToString());
                    if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
                    {
                        SelectedDirectory = candidate;
                        Confirmed = true;
                        Application.RequestStop(this);
                    }
                };
            }

            if (cancelButton != null)
            {
                cancelButton.Clicked += () =>
                {
                    SelectedDirectory = null;
                    Confirmed = false;
                    Application.RequestStop(this);
                };
            }

            if (dirListView != null)
            {
                bool allowNativeEnter = false;
                dirListView.KeyPress += args =>
                {
                    var key = args.KeyEvent.Key;
                    if (key == Key.Enter && !allowNativeEnter)
                    {
                        openButton?.OnClicked();
                        args.Handled = true;
                    }
                    else if (key == Key.CursorRight)
                    {
                        allowNativeEnter = true;
                        try
                        {
                            dirListView.ProcessKey(new KeyEvent(Key.Enter, new KeyModifiers()));
                        }
                        finally
                        {
                            allowNativeEnter = false;
                        }
                        args.Handled = true;
                    }
                    else if (key == Key.CursorLeft)
                    {
                        var current = DirectoryPath?.ToString();
                        var parent = !string.IsNullOrWhiteSpace(current) ? Directory.GetParent(current)?.FullName : null;
                        if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                        {
                            DirectoryPath = parent;
                            args.Handled = true;
                        }
                    }
                };
            }
        }

        private string? ResolveCandidateDirectory(string? nameText)
        {
            var currentDir = DirectoryPath?.ToString();
            if (!string.IsNullOrWhiteSpace(nameText))
            {
                var trimmed = nameText.Trim();
                var combined = Path.IsPathRooted(trimmed) || string.IsNullOrWhiteSpace(currentDir)
                    ? trimmed
                    : Path.Combine(currentDir, trimmed);

                if (Directory.Exists(combined))
                    return Path.GetFullPath(combined);
            }

            var filePath = FilePath?.ToString();
            if (!string.IsNullOrWhiteSpace(filePath) && Directory.Exists(filePath))
                return Path.GetFullPath(filePath);

            if (!string.IsNullOrWhiteSpace(currentDir) && Directory.Exists(currentDir))
                return Path.GetFullPath(currentDir);

            return null;
        }

        private static TextField? FindOpenNameTextField(List<View> views)
        {
            for (int i = 0; i < views.Count - 1; i++)
            {
                if (views[i] is Label label &&
                    label.Text.ToString()!.StartsWith("Open", StringComparison.OrdinalIgnoreCase) &&
                    views[i + 1] is TextField tf)
                {
                    return tf;
                }
            }
            return null;
        }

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
    }

    internal static DirectoryOpenDialog CreateDirectoryOpenDialog(string? initialDirectory = null)
    {
        return new DirectoryOpenDialog(initialDirectory);
    }

    internal static string? ResolveSelectedDirectory(OpenDialog openDialog)
    {
        if (openDialog is DirectoryOpenDialog directoryDialog)
        {
            return directoryDialog.Confirmed ? directoryDialog.SelectedDirectory : null;
        }

        if (openDialog.Canceled)
            return null;

        var firstFilePath = openDialog.FilePaths?.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(firstFilePath) && Directory.Exists(firstFilePath))
            return firstFilePath;

        var filePath = openDialog.FilePath?.ToString();
        if (!string.IsNullOrWhiteSpace(filePath) && Directory.Exists(filePath))
            return filePath;

        var directoryPath = openDialog.DirectoryPath?.ToString();
        if (!string.IsNullOrWhiteSpace(directoryPath) && Directory.Exists(directoryPath))
            return directoryPath;

        return firstFilePath ?? filePath ?? directoryPath;
    }
}
