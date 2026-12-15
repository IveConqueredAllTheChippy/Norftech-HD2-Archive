// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BuildArchiver.Core;
using SteamKit2.Authentication;

namespace BuildArchiver.Gui;

sealed class MainWindow : Window
{
    readonly Settings settings = Settings.Load();
    readonly TextBox store = new() { Watermark = @"e.g. D:\hd2-archive" };
    readonly TextBox import = new() { Watermark = @"optional: TimediversV2 manifests\553850.json" };
    readonly TextBox user = new() { Watermark = "Steam account name" };
    readonly TextBox password = new() { PasswordChar = '•', Watermark = "only needed when not remembered" };
    readonly CheckBox check = new() { Content = "Check Steam for new builds" };
    readonly CheckBox remember = new() { Content = "Remember me", VerticalAlignment = VerticalAlignment.Center };
    readonly NumericUpDown maxDownloads = new() { Minimum = 1, Maximum = 64, Increment = 1, FormatString = "0", Width = 130 };
    readonly Button buildsButton = new() { Content = "Show builds" };
    readonly Button checkButton = new() { Content = "Check for new builds" };
    readonly Button archiveButton = new() { Content = "Archive missing builds" };
    readonly Button selfTestButton = new() { Content = "Self-test" };
    readonly Button stopButton = new() { Content = "Stop", IsEnabled = false };
    readonly TextBox leanBuild = new() { Watermark = "build, e.g. 2024-02-08; blank or all = every build", Width = 300 };
    readonly TextBlock leanEstimate = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    readonly LeanSizes? leanSizes = LeanSizes.LoadShipped();
    readonly CheckBox leanCut = new() { Content = "Cut content only", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBox leanList = new() { Watermark = "optional: only these files (type:hash per line, or a cut-content list)" };
    readonly TextBox leanPatch = new() { Watermark = "optional: also write them as a patch into this folder (Download as patch)" };
    readonly Button leanButton = new() { Content = "Lean download" };
    readonly ProgressBar progress = new() { Minimum = 0, Maximum = 1, Height = 18 };
    readonly TextBlock status = new() { Text = "Ready." };
    readonly TextBox log = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas, Menlo, monospace") };
    CancellationTokenSource? running;

    public MainWindow()
    {
        Title = "BuildArchiver";
        Width = 900;
        Height = 640;
        MinWidth = 640;
        MinHeight = 480;

        store.Text = settings.Store;
        import.Text = settings.Import;
        user.Text = settings.User;
        check.IsChecked = settings.CheckForNewBuilds;
        remember.IsChecked = settings.RememberSignIn;
        ToolTip.SetTip(remember, "Keep the Steam sign-in on this PC so next time needs no password or Steam Guard code.\n" +
            "Like TimediversV2's option, this keeps a sign-in token from Steam, never the password itself;\n" +
            "it is encrypted for your Windows user. Untick to forget it.");
        maxDownloads.Value = settings.MaxDownloads;

        var form = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto"),
            ColumnSpacing = 8,
            RowSpacing = 6,
        };
        void Row(int r, string label, Control field, Control? extra = null)
        {
            var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(l, r);
            form.Children.Add(l);
            Grid.SetRow(field, r);
            Grid.SetColumn(field, 1);
            form.Children.Add(field);
            if (extra != null)
            {
                Grid.SetRow(extra, r);
                Grid.SetColumn(extra, 2);
                form.Children.Add(extra);
            }
        }
        var browseStore = new Button { Content = "Browse..." };
        var browseImport = new Button { Content = "Browse..." };
        Row(0, "Archive folder", store, browseStore);
        Row(1, "Build list to import", import, browseImport);
        Row(2, "Steam account", user);
        Row(3, "Password", password, remember);
        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        options.Children.Add(check);
        options.Children.Add(new TextBlock { Text = "Downloads at once", VerticalAlignment = VerticalAlignment.Center });
        options.Children.Add(maxDownloads);
        Row(4, "", options);
        var leanRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        leanRow.Children.Add(leanBuild);
        leanRow.Children.Add(leanCut);
        leanRow.Children.Add(leanButton);
        ToolTip.SetTip(leanButton, "Download only the Steam chunks that hold this build's cut content (files the newest build\n" +
            "does not have) and what those files reference, instead of the whole build.\n" +
            "Blank or \"all\": every build's cut content in one run (the newest build's tables of contents are read once).\n" +
            "Needs patch-exporter.exe (Norftech HD2 Patch Exporter) in the same folder as BuildArchiver.");
        var browseList = new Button { Content = "Browse..." };
        var browsePatch = new Button { Content = "Browse..." };
        Row(5, "Lean download", leanRow);
        Row(6, "Size", leanEstimate);
        Row(7, "Files", leanList, browseList);
        Row(8, "As patch", leanPatch, browsePatch);
        ToolTip.SetTip(leanEstimate, "From the size table (lean-sizes.tsv.gz next to BuildArchiver), measured on a full archive.\n" +
            "Builds newer than the table are not in it. Parts several downloads share are counted again.");
        void UpdateEstimate()
        {
            var b = leanBuild.Text?.Trim() ?? "";
            leanEstimate.Text = leanSizes == null
                ? "No size table next to BuildArchiver (lean-sizes.tsv.gz)."
                : leanSizes.Estimate(b, LeanJob.IsAll(b), leanCut.IsChecked == true, !string.IsNullOrWhiteSpace(leanList.Text))
                  ?? $"The size table does not know build \"{b}\".";
        }
        leanBuild.TextChanged += (_, _) => UpdateEstimate();
        leanList.TextChanged += (_, _) => UpdateEstimate();
        leanCut.IsCheckedChanged += (_, _) => UpdateEstimate();
        UpdateEstimate();
        browseList.Click += async (_, _) =>
        {
            var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "List of files" });
            if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } p)
                leanList.Text = p;
        };
        browsePatch.Click += async (_, _) =>
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder for the patch (never the game folder)" });
            if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } p)
                leanPatch.Text = p;
        };
        leanButton.Click += async (_, _) => await RunLean();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var b in new[] { buildsButton, checkButton, archiveButton, selfTestButton, stopButton })
            buttons.Children.Add(b);

        var top = new StackPanel { Spacing = 10 };
        top.Children.Add(form);
        top.Children.Add(buttons);
        top.Children.Add(progress);
        top.Children.Add(status);
        var root = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        var logBorder = new Border { Margin = new Thickness(0, 10, 0, 0), Child = log };
        root.Children.Add(logBorder);
        Content = root;

        browseStore.Click += async (_, _) =>
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Archive folder" });
            if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } p)
                store.Text = p;
        };
        browseImport.Click += async (_, _) =>
        {
            var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "TimediversV2 manifests file",
                FileTypeFilter = new[] { new FilePickerFileType("Build list") { Patterns = new[] { "*.json" } } },
            });
            if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } p)
                import.Text = p;
        };
        buildsButton.Click += (_, _) => ShowBuilds();
        checkButton.Click += async (_, _) => await Run("check");
        archiveButton.Click += async (_, _) => await Run("archive");
        selfTestButton.Click += async (_, _) => await Run("selftest");
        stopButton.Click += (_, _) =>
        {
            running?.Cancel();
            status.Text = "Stopping... (what is stored is kept; start again to continue)";
        };
        Closing += (_, _) =>
        {
            running?.Cancel();
            SaveSettings();
        };
        Say("Point the archive folder at an existing archive or an empty folder. The first time, import a " +
            "TimediversV2 manifests file: Steam itself only tells which build is live now, not the older ones.");
    }

    void Say(string msg) => Dispatcher.UIThread.Post(() =>
    {
        log.Text += $"{DateTime.Now:HH:mm:ss}  {msg}\n";
        log.CaretIndex = log.Text.Length;
    });

    JobSettings Job() => new()
    {
        Store = store.Text?.Trim() ?? "",
        Import = string.IsNullOrWhiteSpace(import.Text) ? null : import.Text.Trim(),
        User = user.Text?.Trim() ?? "",
        CheckForNewBuilds = check.IsChecked == true,
        MaxDownloads = (int)(maxDownloads.Value ?? 16),
        RememberSignIn = remember.IsChecked == true,
    };

    void SaveSettings()
    {
        settings.Store = store.Text ?? "";
        settings.Import = import.Text ?? "";
        settings.User = user.Text ?? "";
        settings.CheckForNewBuilds = check.IsChecked == true;
        settings.RememberSignIn = remember.IsChecked == true;
        settings.MaxDownloads = (int)(maxDownloads.Value ?? 16);
        settings.Save();
    }

    void ShowBuilds()
    {
        try
        {
            var s = Job();
            if (s.Store == "")
                throw new ArgumentException("Choose the archive folder first.");
            var job = new ArchiveJob(s);
            job.Log += Say;
            var plan = job.Plan(job.LoadList());
            import.Text = ""; // imported once; the archive keeps its own list
            var st = ChunkStore.Open(s.Store);
            foreach (var b in plan)
                Say($"  {(st.IsDone(b) ? "archived" : st.IsLean(b) ? "lean" : "missing "),-9} {b.Date,-19} {b.Branch,-10} {b.Title}");
            Say($"{plan.Count} builds, {plan.Count(st.IsDone)} archived. Archive holds {st.ChunkCount:N0} chunks.");
            SaveSettings();
        }
        catch (Exception e)
        {
            Say($"STOP: {e.Message}");
        }
    }

    async Task Run(string what)
    {
        var s = Job();
        SaveSettings();
        var job = new ArchiveJob(s);
        job.Log += Say;
        job.Progress += p => Dispatcher.UIThread.Post(() =>
        {
            progress.Value = p.BytesTotal > 0 ? (double)p.BytesDone / p.BytesTotal : 0;
            status.Text = p.Stage switch
            {
                "manifests" => $"Build {p.BuildNumber} of {p.BuildCount} ({p.Build.Date} {p.Build.Branch}): reading manifests...",
                "chunks" => $"Build {p.BuildNumber} of {p.BuildCount} ({p.Build.Date} {p.Build.Branch}): " +
                            $"{p.ChunksDone:N0} of {p.ChunksTotal:N0} chunks, {p.BytesDone / 1e9:F2} of {p.BytesTotal / 1e9:F2} GB, " +
                            $"{p.BytesPerSecond / (1 << 20):F1} MB/s",
                _ => $"Build {p.BuildNumber} of {p.BuildCount} ({p.Build.Date} {p.Build.Branch}) done.",
            };
        });
        running = new CancellationTokenSource();
        SetBusy(true);
        var pw = password.Text ?? "";
        try
        {
            bool ok = what == "selftest"
                ? await Task.Run(() => job.SelfTestAsync(50, () => Need(pw), new GuardPrompt(this), running.Token))
                : await Task.Run(() => job.RunAsync(what == "archive", () => Need(pw), new GuardPrompt(this), running.Token));
            import.Text = "";
            status.Text = ok ? "Finished." : "Stopped; see the log.";
        }
        catch (OperationCanceledException)
        {
            status.Text = "Stopped. Start again to continue where it left off.";
            Say("Stopped.");
        }
        catch (Exception e)
        {
            status.Text = "Stopped with an error; see the log.";
            Say($"STOP: {SteamSession.Explain(e)}");
        }
        finally
        {
            password.Text = "";
            running = null;
            SetBusy(false);
        }
    }

    async Task RunLean()
    {
        var s = Job();
        SaveSettings();
        var l = new LeanSettings
        {
            Build = leanBuild.Text?.Trim() ?? "",
            Cut = leanCut.IsChecked == true,
            ListFile = string.IsNullOrWhiteSpace(leanList.Text) ? null : leanList.Text.Trim(),
            PatchOut = string.IsNullOrWhiteSpace(leanPatch.Text) ? null : leanPatch.Text.Trim(),
        };
        var job = new LeanJob(s, l);
        job.Log += Say;
        job.Progress += (chunks, bytes) => Dispatcher.UIThread.Post(() =>
            status.Text = $"Lean download: {chunks:N0} chunks, {bytes / 1048576.0:F1} MiB downloaded");
        running = new CancellationTokenSource();
        SetBusy(true);
        progress.IsIndeterminate = true;
        var pw = password.Text ?? "";
        try
        {
            bool ok = await Task.Run(() => job.RunAsync(() => Need(pw), new GuardPrompt(this), running.Token));
            status.Text = ok ? "Lean download finished." : "Stopped; see the log.";
        }
        catch (OperationCanceledException)
        {
            status.Text = "Stopped. Downloaded chunks are kept; start again to continue.";
            Say("Stopped.");
        }
        catch (Exception e)
        {
            status.Text = "Stopped with an error; see the log.";
            Say($"STOP: {SteamSession.Explain(e)}");
        }
        finally
        {
            progress.IsIndeterminate = false;
            password.Text = "";
            running = null;
            SetBusy(false);
        }
    }

    static string Need(string pw) =>
        pw != "" ? pw : throw new ArgumentException("Steam needs your password this time: enter it and start again.");

    void SetBusy(bool busy)
    {
        foreach (var b in new[] { buildsButton, checkButton, archiveButton, selfTestButton, leanButton })
            b.IsEnabled = !busy;
        stopButton.IsEnabled = busy;
    }

    /// <summary>Answers Steam Guard with small dialogs.</summary>
    sealed class GuardPrompt(MainWindow owner) : IAuthenticator
    {
        public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect) =>
            Ask((previousCodeWasIncorrect ? "That code was not accepted. " : "") + "Enter the code from your Steam Guard mobile app:");

        public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect) =>
            Ask((previousCodeWasIncorrect ? "That code was not accepted. " : "") + $"Enter the Steam Guard code sent to {email}:");

        public Task<bool> AcceptDeviceConfirmationAsync()
        {
            owner.Say("Approve the sign-in in the Steam mobile app (waiting for it)...");
            return Task.FromResult(true);
        }

        Task<string> Ask(string question) => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var box = new TextBox();
            var ok = new Button { Content = "OK", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right };
            var panel = new StackPanel { Margin = new Thickness(16), Spacing = 10 };
            panel.Children.Add(new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(box);
            panel.Children.Add(ok);
            var dialog = new Window
            {
                Title = "Steam Guard",
                Width = 380,
                SizeToContent = SizeToContent.Height,
                Content = panel,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                CanResize = false,
            };
            ok.Click += (_, _) => dialog.Close(box.Text ?? "");
            dialog.Opened += (_, _) => box.Focus();
            return await dialog.ShowDialog<string?>(owner) ?? "";
        });
    }
}
