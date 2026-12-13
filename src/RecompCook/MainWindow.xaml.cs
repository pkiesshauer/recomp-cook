using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace RecompCook;

public partial class MainWindow : Window
{
    enum CheckKind { Ok, Fail, Warn, Pending, Info }

    static readonly Brush Green = Brush("#16A34A"), Red = Brush("#DC2626"), Amber = Brush("#D97706"), Gray = Brush("#6B7280"), Ink = Brush("#111827");

    readonly AppPaths paths;
    readonly RecipeStore store;
    readonly ConcurrentQueue<string> logQueue = new();
    readonly DispatcherTimer logTimer, inputDebounce;
    readonly Dictionary<string, Control> settingControls = new();
    readonly Dictionary<string, TextBlock> settingHints = new();
    readonly Dictionary<InputSpec, (FrameworkElement Row, TextBox Box)> extraInputs = new();

    Recipe? recipe;
    Dictionary<string, string> stored = new();
    readonly Dictionary<string, string> locked = new();

    List<MatchedInput>? matches;
    bool matching;
    string? matchProgress, matchError;
    CancellationTokenSource? matchCts, runCts;

    DockerStatus.State dockerState = DockerStatus.State.Checking;
    string dockerMsg = "Checking Docker…";
    bool dockerStarting;

    bool running, loading, updating;
    UpdateInfo? update;
    readonly Dictionary<string, UpdateInfo?> updateChecks = new(); // once per recipe while the app is open
    string? lastReportDir;
    string? lastReportRecipe;

    public MainWindow(string? finishedUpdate = null)
    {
        InitializeComponent();
        paths = AppPaths.Init();
        RunnerFiles.Extract(paths);
        store = new RecipeStore(paths);
        var beside = Path.GetDirectoryName(Environment.ProcessPath ?? "");
        var besideAdded = string.IsNullOrEmpty(beside) ? new List<string>() : store.ImportBesideApp(beside);
        if (besideAdded.Count > 0) store.State.LastRecipe = besideAdded[0];
        VersionText.Text = "v" + AppInfo.Version;

        logTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (_, _) => FlushLog(), Dispatcher);
        inputDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        inputDebounce.Tick += (_, _) => { inputDebounce.Stop(); RevalidateInputs(); };

        foreach (var err in store.LoadErrors) AppendLog("WARNING: " + err);
        RefreshRecipes(store.State.LastRecipe);
        Loaded += async (_, _) =>
        {
            if (finishedUpdate != null) FinishUpdate(finishedUpdate);
            else Updater.CleanUp(null);
            await CheckDockerAsync();
        };
    }

    static Brush Brush(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;

    // ───────────── Recipes ─────────────

    void RefreshRecipes(string? selectId)
    {
        loading = true;
        RecipeCombo.ItemsSource = null;
        RecipeCombo.ItemsSource = store.Recipes;
        loading = false;
        RecipeEmptyHint.Visibility = store.Recipes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var sel = store.Recipes.FirstOrDefault(r => r.Id == selectId) ?? store.Recipes.FirstOrDefault();
        if (sel != null) RecipeCombo.SelectedItem = sel;
        else LoadRecipe(null);
    }

    void RecipeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!loading) LoadRecipe(RecipeCombo.SelectedItem as Recipe);
    }

    void LoadRecipe(Recipe? r)
    {
        recipe = r;
        matchCts?.Cancel();
        matches = null;
        matchError = null;
        matching = false;
        locked.Clear();
        RemoveRecipeButton.IsEnabled = r != null;

        loading = true;
        InputBox.Text = r == null ? "" : store.State.For(r.Id).Input ?? "";
        OutputBox.Text = r == null ? "" : store.State.For(r.Id).Output ?? "";
        loading = false;

        if (r == null)
        {
            RecipeDescription.Text = RecipeNotes.Text = RecipeMeta.Text = "";
            SettingsPanel.Children.Clear();
            AdvancedPanel.Children.Clear();
            settingControls.Clear();
            NoSettingsHint.Visibility = Visibility.Visible;
            UpdateChecks();
            return;
        }

        store.State.LastRecipe = r.Id;
        store.SaveState();

        RecipeDescription.Text = r.Description;
        RecipeNotes.Text = r.Notes ?? "";
        RecipeNotes.Visibility = string.IsNullOrWhiteSpace(r.Notes) ? Visibility.Collapsed : Visibility.Visible;
        var meta = new List<string> { $"Recipe version {r.Version}" };
        if (r.Tested != null) meta.Add($"tested {r.Tested}");
        if (r.HasRepo) meta.Add($"source {r.Source.Repo} @ {Short(r.Source.Commit)}");
        if (r.IsLinked) meta.Add($"dev folder: {r.Dir}");
        RecipeMeta.Text = string.Join("  ·  ", meta);

        var inputRow = NeedsInput(r) ? Visibility.Visible : Visibility.Collapsed;
        InputLabel.Visibility = InputBox.Visibility = InputBrowseButton.Visibility = inputRow;
        InputLabel.Text = r.PicksFile ? "Your game file" : "Your game files";

        stored = SettingsFile.Load(paths, r.Id);
        BuildExtraInputs(r); // after the settings: a row may depend on one
        BuildSettingsUI();
        RevalidateInputs();
        _ = CheckForUpdateAsync(r);
    }

    // ───────────── Updates ─────────────

    async Task CheckForUpdateAsync(Recipe r)
    {
        update = null;
        UpdateBar.Visibility = Visibility.Collapsed;
        if (!updateChecks.TryGetValue(r.Id, out var found))
        {
            try { found = await Updater.CheckAsync(r, CancellationToken.None); }
            catch { found = null; } // offline or GitHub unreachable: no update shown, nothing to report
            updateChecks[r.Id] = found;
        }
        // The recipe may have been updated meanwhile: only offer what is still newer.
        if (found == null || recipe != r || !Updater.IsNewer(found.Version, r.Version)) return;
        update = found;
        UpdateText.Text = $"Update available: version {found.Version} (you have {r.Version}).";
        UpdateButton.IsEnabled = !running;
        UpdateBar.Visibility = Visibility.Visible;
    }

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (recipe == null || update == null || running || updating) return;
        var r = recipe;
        var u = update;
        var notes = Updater.ShortNotes(u.Notes);
        var ask = $"Update {r.Name} to version {u.Version}" + (u.AppVersion != null ? $", and Recomp Cook to {u.AppVersion}?" : "?") + "\n\n" +
                  (notes.Length > 0 ? "What's new:\n" + notes + "\n\n" : "") +
                  (u.AppNotes != null ? "What's new in Recomp Cook:\n" + u.AppNotes + "\n\n" : "") +
                  "The game folder and your saves stay as they are. Click Run afterwards to build the update.";
        if (MessageBox.Show(this, ask, "Recomp Cook", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

        updating = true;
        TopPanel.IsEnabled = false;
        RunButton.IsEnabled = false;
        Progress.Value = 0;
        SetStatus($"Downloading {r.Name} {u.Version}…", Ink);
        string? dir = null;
        try
        {
            var progress = new Progress<double>(p => Progress.Value = p);
            dir = await Updater.DownloadAsync(u, progress, CancellationToken.None);
            var package = Updater.RecipeIn(dir) ?? throw new InvalidDataException("The download has no recipe in it.");
            if (Updater.NewerAppIn(dir) is string exe)
            {
                AppendLog($"Updating Recomp Cook and {r.Name} {u.Version}: restarting…");
                Updater.ReplaceAndRestart(exe, dir);
                Application.Current.Shutdown();
                return;
            }
            var added = await Task.Run(() => store.Import(package));
            AppendLog($"Updated recipe: {added.Name} v{added.Version}");
            Updater.CleanUp(dir);
            updateChecks.Remove(added.Id);
            updating = false;
            TopPanel.IsEnabled = true;
            RefreshRecipes(added.Id);
            SetStatus($"Updated to version {added.Version}. Click Run to build it.", Green);
        }
        catch (Exception ex)
        {
            if (dir != null) Updater.CleanUp(dir);
            updating = false;
            TopPanel.IsEnabled = true;
            UpdateChecks();
            SetStatus(ex is UnauthorizedAccessException
                ? "The update didn't work: Recomp Cook can't replace itself in this folder. Move RecompCook.exe to a folder of your own (Documents, for example) and try again."
                : "The update didn't work: " + ex.Message, Red);
            AppendLog("Update failed: " + ex);
        }
        finally { Progress.Value = 0; }
    }

    /// <summary>This app was just put in place by an update: install the recipe it brought.</summary>
    void FinishUpdate(string dir)
    {
        try
        {
            var package = Updater.RecipeIn(dir) ?? throw new InvalidDataException("The download has no recipe in it.");
            var added = store.Import(package);
            AppendLog($"Updated to Recomp Cook {AppInfo.Version} and {added.Name} v{added.Version}");
            RefreshRecipes(added.Id);
            SetStatus($"Updated to version {added.Version} (Recomp Cook {AppInfo.Version}). Click Run to build it.", Green);
        }
        catch (Exception ex)
        {
            SetStatus("The update didn't finish: " + ex.Message, Red);
            AppendLog("Update failed: " + ex);
        }
        finally { Updater.CleanUp(dir); }
    }

    static bool NeedsInput(Recipe? r) => r != null && r.Inputs.Count > 0;

    static string Short(string? sha) => sha == null ? "?" : sha.Length > 10 ? sha[..10] : sha;

    async void AddRecipe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a recipe",
            Filter = "Recipes (*.recipe, *.zip, recipe.json)|*.recipe;*.zip;recipe.json|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) == true) await ImportRecipeAsync(dlg.FileName);
    }

    async Task ImportRecipeAsync(string path)
    {
        try
        {
            var r = await Task.Run(() => store.Import(path));
            AppendLog($"Added recipe: {r.Name} v{r.Version}");
            RefreshRecipes(r.Id);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "That recipe couldn't be added:\n\n" + ex.Message, "Recomp Cook",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    void RemoveRecipe_Click(object sender, RoutedEventArgs e)
    {
        if (recipe == null) return;
        var what = recipe.IsLinked ? "unlink the dev folder" : "remove it";
        if (MessageBox.Show(this, $"Remove '{recipe.Name}' from the list?\n\nThis will {what}. Your game files and built output are not touched.",
                "Recomp Cook", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        store.Remove(recipe);
        RefreshRecipes(null);
    }

    // ───────────── Settings ─────────────

    Dictionary<string, string> Effective() =>
        recipe == null ? new() : SettingsFile.Effective(recipe, stored, locked);

    void BuildSettingsUI()
    {
        SettingsPanel.Children.Clear();
        AdvancedPanel.Children.Clear();
        settingControls.Clear();
        settingHints.Clear();
        if (recipe == null) return;

        var eff = Effective();
        foreach (var s in recipe.AllSettings())
            (s.Advanced ? AdvancedPanel : SettingsPanel).Children.Add(BuildSettingRow(s, eff[s.Key]));
        NoSettingsHint.Visibility = SettingsPanel.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    FrameworkElement BuildSettingRow(SettingSpec s, string value)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var label = new TextBlock { Text = s.Label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 10, 0) };
        grid.Children.Add(label);

        Control ctl;
        switch (s.Type)
        {
            case "choice":
                var cb = new ComboBox
                {
                    ItemsSource = s.Options, DisplayMemberPath = nameof(SettingOption.Display),
                    MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 3, 6, 3),
                    SelectedItem = s.Options.FirstOrDefault(o => o.Value == value),
                };
                cb.SelectionChanged += (_, _) => { if (!loading && cb.SelectedItem is SettingOption o) OnSettingChanged(s.Key, o.Value); };
                ctl = cb;
                break;
            case "bool":
                var ch = new CheckBox { IsChecked = value == "true", VerticalAlignment = VerticalAlignment.Center };
                ch.Checked += (_, _) => { if (!loading) OnSettingChanged(s.Key, "true"); };
                ch.Unchecked += (_, _) => { if (!loading) OnSettingChanged(s.Key, "false"); };
                ctl = ch;
                break;
            default:
                var tb = new TextBox { Text = value, MinWidth = 280, HorizontalAlignment = HorizontalAlignment.Left };
                tb.TextChanged += (_, _) => { if (!loading) OnSettingChanged(s.Key, tb.Text.Trim()); };
                ctl = tb;
                break;
        }
        Grid.SetColumn(ctl, 1);
        grid.Children.Add(ctl);

        var hint = new TextBlock { Text = s.Description, Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 3, 0, 0) };
        Grid.SetRow(hint, 1);
        Grid.SetColumn(hint, 1);
        grid.Children.Add(hint);

        settingControls[s.Key] = ctl;
        settingHints[s.Key] = hint;
        return grid;
    }

    void OnSettingChanged(string key, string value)
    {
        if (recipe == null) return;
        stored[key] = value;
        try { SettingsFile.Save(paths, recipe, stored); } catch { /* not fatal */ }
        ShowExtraInputs();
        // An input that depends on this setting is needed, or not needed, now.
        if (recipe.Inputs.Any(i => i.When?.ContainsKey(key) == true)) RevalidateInputs();
        else UpdateChecks();
    }

    /// <summary>Shows values chosen automatically from the recognized game file and locks those controls.</summary>
    void ApplyLocks()
    {
        if (recipe == null) return;
        var eff = Effective();
        loading = true;
        foreach (var s in recipe.AllSettings())
        {
            if (!settingControls.TryGetValue(s.Key, out var ctl)) continue;
            bool isLocked = locked.ContainsKey(s.Key);
            var v = eff[s.Key];
            switch (ctl)
            {
                case ComboBox cb: cb.SelectedItem = s.Options.FirstOrDefault(o => o.Value == v); break;
                case CheckBox ch: ch.IsChecked = v == "true"; break;
                case TextBox tb when tb.Text.Trim() != v: tb.Text = v; break;
            }
            ctl.IsEnabled = !isLocked;
            settingHints[s.Key].Text = isLocked ? s.Description + "  (Set automatically from your game file.)" : s.Description;
        }
        loading = false;
    }

    // ───────────── Folders & input checking ─────────────

    /// <summary>A row for each further file the recipe asks for, such as a second disc.</summary>
    void BuildExtraInputs(Recipe r)
    {
        ExtraInputsPanel.Children.Clear();
        extraInputs.Clear();
        foreach (var spec in r.ExtraFiles)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = new TextBlock { Text = spec.Label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 10, 0) };
            var box = new TextBox { Margin = new Thickness(0, 3, 8, 3), ToolTip = string.IsNullOrWhiteSpace(spec.Description) ? null : spec.Description };
            loading = true;
            box.Text = store.State.For(r.Id).Files.TryGetValue(spec.Id, out var saved) ? saved : "";
            loading = false;
            box.TextChanged += (_, _) =>
            {
                if (loading || recipe == null) return;
                store.State.For(recipe.Id).Files[spec.Id] = box.Text.Trim();
                store.SaveState();
                inputDebounce.Stop();
                inputDebounce.Start();
            };
            var browse = new Button { Content = "Browse…", Margin = new Thickness(0, 3, 0, 3) };
            browse.Click += (_, _) =>
            {
                if (PickFile(spec, box.Text.Length > 0 ? box.Text : InputBox.Text) is not { } p) return;
                box.Text = p;
                inputDebounce.Stop();
                RevalidateInputs();
            };
            Grid.SetColumn(box, 1);
            Grid.SetColumn(browse, 2);
            grid.Children.Add(label);
            grid.Children.Add(box);
            grid.Children.Add(browse);
            ExtraInputsPanel.Children.Add(grid);
            extraInputs[spec] = (grid, box);
        }
        ShowExtraInputs();
    }

    /// <summary>A file only some settings need (its "when") is shown only with those settings.</summary>
    void ShowExtraInputs()
    {
        var eff = Effective();
        foreach (var (spec, (row, _)) in extraInputs)
            row.Visibility = spec.AppliesTo(eff) ? Visibility.Visible : Visibility.Collapsed;
    }

    Dictionary<string, string> PickedFiles() => extraInputs.ToDictionary(kv => kv.Key.Id, kv => kv.Value.Box.Text.Trim());

    void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (loading || recipe == null) return;
        store.State.For(recipe.Id).Input = InputBox.Text.Trim();
        store.SaveState();
        inputDebounce.Stop();
        inputDebounce.Start();
    }

    /// <summary>The folder the recipe makes in the output folder, from its settings program ("Game/Setup.exe").</summary>
    static string? GameFolder(Recipe r) =>
        r.SettingsProgram?.Replace('\\', '/').Split('/') is { Length: > 1 } parts ? parts[0] : null;

    void OutputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (loading || recipe == null) return;
        store.State.For(recipe.Id).Output = OutputBox.Text.Trim();
        store.SaveState();
        UpdateChecks();
    }

    void BrowseInput_Click(object sender, RoutedEventArgs e)
    {
        if (recipe == null) return;
        var p = recipe.PicksFile
            ? PickFile(recipe.Inputs[0], InputBox.Text)
            : PickFolder("Choose the folder that contains your game files", InputBox.Text);
        if (p == null) return;
        InputBox.Text = p;
        inputDebounce.Stop();
        RevalidateInputs();
    }

    void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        var p = PickFolder("Choose where the finished game should go", OutputBox.Text);
        if (p != null) OutputBox.Text = p;
    }

    string? PickFile(InputSpec spec, string current)
    {
        var globs = string.Join(";", spec.FileTypes);
        var d = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose your game file: " + spec.Label,
            Filter = $"Game file ({globs})|{globs}|All files|*.*",
        };
        current = current.Trim();
        var folder = Directory.Exists(current) ? current : Path.GetDirectoryName(current);
        if (Directory.Exists(folder)) d.InitialDirectory = Path.GetFullPath(folder);
        return d.ShowDialog(this) == true ? d.FileName : null;
    }

    static string? PickFolder(string title, string current)
    {
        using var d = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = title, UseDescriptionForTitle = true, ShowNewFolderButton = true,
        };
        if (Directory.Exists(current.Trim())) d.SelectedPath = current.Trim();
        return d.ShowDialog() == System.Windows.Forms.DialogResult.OK ? d.SelectedPath : null;
    }

    async void RevalidateInputs()
    {
        matchCts?.Cancel();
        var cts = matchCts = new CancellationTokenSource();
        matches = null;
        matchError = null;
        locked.Clear();

        var path = InputBox.Text.Trim();
        var r = recipe;
        if (r != null && !NeedsInput(r))
        {
            matching = false;
            matches = new List<MatchedInput>();
            ApplyLocks();
            UpdateChecks();
            return;
        }
        var pathProblem = r == null || path.Length == 0 ? null : InputMatcher.PathProblem(r, path);
        if (r == null || path.Length == 0 || pathProblem != null)
        {
            matching = false;
            matchError = pathProblem;
            ApplyLocks();
            UpdateChecks();
            return;
        }

        matching = true;
        matchProgress = "Looking at your game files…";
        UpdateChecks();
        try
        {
            var progress = new Progress<string>(m =>
            {
                if (cts.IsCancellationRequested) return;
                matchProgress = m;
                UpdateChecks();
            });
            var picked = PickedFiles();
            var eff = Effective();
            var result = await Task.Run(() => InputMatcher.MatchAsync(r, path, picked, eff, progress, cts.Token));
            if (cts.IsCancellationRequested) return;
            matches = result;
            // A further file found next to the game file fills its empty row, so the player sees which one is used.
            foreach (var m in result.Where(m => m.FullPath != null && m.Spec != r.Inputs[0]))
                if (extraInputs.TryGetValue(m.Spec, out var row) && row.Box.Text.Trim().Length == 0)
                {
                    loading = true;
                    row.Box.Text = m.FullPath!;
                    loading = false;
                    store.State.For(r.Id).Files[m.Spec.Id] = m.FullPath!;
                    store.SaveState();
                }
            foreach (var m in result)
                foreach (var kv in m.Variant?.Set ?? new())
                    locked[kv.Key] = kv.Value;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            matchError = "Couldn't read your game files: " + ex.Message;
        }
        matching = false;
        ApplyLocks();
        UpdateChecks();
    }

    static string? OutputProblem(string input, string output, bool inputIsFile)
    {
        if (!Path.IsPathFullyQualified(output)) return "Use a full folder path for the output, like D:\\Games\\Built.";
        if (input.Length == 0 || !Path.IsPathFullyQualified(input)) return null;
        var i = Path.GetFullPath(input).TrimEnd('\\') + "\\";
        var o = Path.GetFullPath(output).TrimEnd('\\') + "\\";
        if (inputIsFile)
            return i.StartsWith(o, StringComparison.OrdinalIgnoreCase)
                ? "Your game file is inside the output folder. Choose a different or new folder for the result." : null;
        if (o.StartsWith(i, StringComparison.OrdinalIgnoreCase) || i.StartsWith(o, StringComparison.OrdinalIgnoreCase))
            return "The output folder must be separate from the game files folder (not inside it, and not containing it).";
        return null;
    }

    // ───────────── Ready check ─────────────

    void UpdateChecks()
    {
        GameSettingsButton.Visibility = string.IsNullOrWhiteSpace(recipe?.SettingsProgram) ? Visibility.Collapsed : Visibility.Visible;
        ChecksPanel.Children.Clear();
        bool ok = true;

        bool choice = recipe?.CanBuildDirect == true;
        var without = MakeButton("Build without Docker", (_, _) => ChooseRoute("direct"));
        switch (dockerState)
        {
            case var _ when UsesDirect:
                var use = new List<Button>();
                if (dockerState is DockerStatus.State.Ok or DockerStatus.State.NotRunning) use.Add(MakeButton("Use Docker", (_, _) => ChooseRoute("docker")));
                var missing = Toolbox.For(recipe!).Where(t => !Toolbox.Has(t)).Sum(t => (double)t.Bytes);
                AddCheck(CheckKind.Ok, "Building without Docker" + (missing > 0 ? $". {Cleanup.Text(missing)} of tools will be downloaded first; you'll see the list before that." : "."), use.ToArray());
                break;
            case DockerStatus.State.Ok:
                AddCheck(CheckKind.Ok, dockerMsg, choice ? new[] { without } : Array.Empty<Button>());
                break;
            case DockerStatus.State.Checking:
                AddCheck(CheckKind.Pending, dockerMsg);
                ok = false;
                break;
            default:
                ok = false;
                var buttons = new List<Button>();
                if (dockerState == DockerStatus.State.NotRunning && DockerStatus.DesktopExe() != null && !dockerStarting)
                    buttons.Add(MakeButton("Start Docker", StartDocker_Click));
                buttons.Add(MakeButton("Check again", async (_, _) => await CheckDockerAsync()));
                if (choice) buttons.Add(without);
                AddCheck(CheckKind.Fail, dockerMsg, buttons.ToArray());
                break;
        }

        if (recipe == null)
        {
            AddCheck(CheckKind.Pending, "Choose or add a recipe.");
            ok = false;
        }
        else
        {
            var input = NeedsInput(recipe) ? InputBox.Text.Trim() : "";
            if (!NeedsInput(recipe)) { /* nothing to check: this recipe needs no files */ }
            else if (input.Length == 0) { AddCheck(CheckKind.Pending, recipe.PicksFile ? $"Choose your game file: {recipe.Inputs[0].Label}." : "Choose the folder that contains your game files."); ok = false; }
            else if (matchError != null) { AddCheck(CheckKind.Fail, matchError); ok = false; }
            else if (matching) { AddCheck(CheckKind.Pending, matchProgress ?? "Checking your game files…"); ok = false; }
            else if (matches != null)
            {
                foreach (var m in matches.Where(m => !m.Skipped)) AddCheck(m.Ok ? CheckKind.Ok : CheckKind.Fail, m.Message);
                ok &= matches.All(m => m.Ok);
            }
            else ok = false;

            var output = OutputBox.Text.Trim();
            var problem = output.Length == 0 ? null : OutputProblem(input, output, recipe.PicksFile);
            if (output.Length == 0) { AddCheck(CheckKind.Pending, "Choose where the finished files should go."); ok = false; }
            else if (problem != null) { AddCheck(CheckKind.Fail, problem); ok = false; }
            else
            {
                bool hasFiles = false;
                try
                {
                    hasFiles = Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output)
                        .Any(p => !Path.GetFileName(p).Equals(ReportWriter.FolderName, StringComparison.OrdinalIgnoreCase));
                }
                catch { }
                // A folder this recipe built before is expected to have files: the overview below says what changes.
                bool ours = store.State.For(recipe.Id).Builds.ContainsKey(UpToDate.Key(output));
                if (hasFiles && !ours) AddCheck(CheckKind.Warn, "The output folder already has files in it. Files with the same names will be replaced.");
                else AddCheck(CheckKind.Ok, "Output folder: " + output);
            }

            var eff = Effective();
            foreach (var s in recipe.AllSettings())
            {
                var err = s.Validate(eff[s.Key]);
                if (err == null) continue;
                AddCheck(CheckKind.Fail, $"Setting '{s.Label}' {err}.");
                ok = false;
            }

            // What Run will do, once everything it depends on is known.
            if (ok && matches != null && problem == null && output.Length > 0)
            {
                try
                {
                    var r = recipe;
                    var plan = BuildPlan.Make(store, r, eff, matches, paths, Path.GetFullPath(output), UsesDirect);
                    AddCheck(plan.Built ? CheckKind.Ok : CheckKind.Info, plan.Headline,
                        MakeButton("Details", (_, _) => MessageBox.Show(this, plan.Details(r), "What Run will do", MessageBoxButton.OK, MessageBoxImage.Information)));
                }
                catch (Exception ex) { AddCheck(CheckKind.Warn, "Couldn't tell what Run will do: " + ex.Message); }
            }
        }

        RunButton.IsEnabled = ok && !running;
        if (!running && ok && StatusText.Tag == null) StatusText.Text = "Ready. Click Run.";
        else if (!running && !ok && StatusText.Tag == null) StatusText.Text = "Fill in the steps above, then click Run.";
    }

    void AddCheck(CheckKind kind, string text, params Button[] buttons)
    {
        var (icon, color) = kind switch
        {
            CheckKind.Ok => ("✔", Green),
            CheckKind.Fail => ("✖", Red),
            CheckKind.Warn => ("⚠", Amber),
            CheckKind.Info => ("▶", Ink),
            _ => ("…", Gray),
        };
        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
        var iconBlock = new TextBlock { Text = icon, Foreground = color, Width = 22, FontWeight = FontWeights.Bold };
        DockPanel.SetDock(iconBlock, Dock.Left);
        row.Children.Add(iconBlock);
        foreach (var b in buttons)
        {
            DockPanel.SetDock(b, Dock.Right);
            b.Margin = new Thickness(6, 0, 0, 0);
            row.Children.Add(b);
        }
        row.Children.Add(new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
            Foreground = kind == CheckKind.Fail ? Red : Ink,
        });
        ChecksPanel.Children.Add(row);
    }

    static Button MakeButton(string text, RoutedEventHandler onClick)
    {
        var b = new Button { Content = text, Padding = new Thickness(10, 2, 10, 2), MinWidth = 0 };
        b.Click += onClick;
        return b;
    }

    // ───────────── Docker ─────────────

    /// <summary>Docker when it's installed, unless the player chose otherwise for this recipe.</summary>
    bool UsesDirect => recipe is { CanBuildDirect: true } && store.State.For(recipe.Id).Route switch
    {
        "direct" => true,
        "docker" => false,
        _ => dockerState == DockerStatus.State.NotInstalled,
    };

    void ChooseRoute(string route)
    {
        if (recipe == null) return;
        store.State.For(recipe.Id).Route = route;
        store.SaveState();
        UpdateChecks();
    }

    async Task CheckDockerAsync()
    {
        dockerState = DockerStatus.State.Checking;
        dockerMsg = "Checking Docker…";
        UpdateChecks();
        (dockerState, dockerMsg) = await DockerStatus.CheckAsync();
        UpdateChecks();
    }

    async void StartDocker_Click(object sender, RoutedEventArgs e)
    {
        dockerStarting = true;
        dockerState = DockerStatus.State.Checking;
        dockerMsg = "Starting Docker Desktop… (this can take a minute or two)";
        UpdateChecks();
        (dockerState, dockerMsg) = await DockerStatus.StartAsync();
        dockerStarting = false;
        UpdateChecks();
    }

    // ───────────── Run ─────────────

    async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (recipe == null || matches == null || running) return;
        var r = recipe;
        var inputs = matches;
        var input = NeedsInput(r) ? Path.GetFullPath(InputBox.Text.Trim()) : "";
        var output = Path.GetFullPath(OutputBox.Text.Trim());
        // The recipe makes its game folder inside the output folder: choosing that game folder itself would build a
        // second copy inside it, which the game's shortcut or launcher never starts.
        if (GameFolder(r) is { } game && Path.GetDirectoryName(output.TrimEnd('\\')) is { } parent
            && string.Equals(Path.GetFileName(output.TrimEnd('\\')), game, StringComparison.OrdinalIgnoreCase))
        {
            var answer = MessageBox.Show(this,
                $"This is the game folder itself. Recomp Cook makes a folder named \"{game}\" inside the folder you choose, " +
                $"so this would build a second copy in:\n\n{Path.Combine(output, game)}\n\n" +
                $"Build into the folder above instead? That updates the game in \"{output}\".\n\n{parent}",
                "Recomp Cook", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) return;
            if (answer == MessageBoxResult.Yes) { OutputBox.Text = parent; output = parent; }
        }
        try { Directory.CreateDirectory(output); }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't create the output folder:\n\n" + ex.Message, "Recomp Cook", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var settings = Effective();
        bool direct = UsesDirect;
        var plan = BuildPlan.Make(store, r, settings, inputs, paths, output, direct);
        if (plan.Built)
        {
            Progress.IsIndeterminate = false;
            Progress.Value = 100;
            SetStatus($"Already built from this recipe, game file and settings: nothing to do. Your files are in {output}\n"
                      + "To build it again anyway, tick Clean build under the advanced settings.", Green);
            return;
        }
        if (direct && !DirectDialog.Agreed(r, store) && !DirectDialog.Ask(r, store, this)) return;
        UpToDate.Forget(store, r, output); // what's there now won't be what was built until this run ends well

        SetRunning(true);
        LogBox.Clear();
        while (logQueue.TryDequeue(out _)) { }
        SetStatus("Starting…", Ink);
        Progress.Value = 0;
        Progress.IsIndeterminate = true;

        runCts = new CancellationTokenSource();
        var runner = new BuildRunner();
        runner.Line += l => logQueue.Enqueue(l);
        runner.Phase += p => Dispatcher.InvokeAsync(() => SetStatus(p, Ink));
        runner.Setup += (done, text) => Dispatcher.InvokeAsync(() =>
        {
            Progress.IsIndeterminate = false;
            Progress.Value = done * 100;
            SetStatus(text, Ink);
        });
        runner.Step += (n, t, text) => Dispatcher.InvokeAsync(() =>
        {
            Progress.IsIndeterminate = false;
            Progress.Value = Math.Clamp((n - 1) * 100.0 / Math.Max(t, 1), 0, 100);
            SetStatus($"Step {n} of {t}: {text}", Ink);
        });

        var started = DateTime.Now;
        int code;
        try
        {
            code = await runner.RunAsync(new RunRequest(r, input, output, settings, inputs, paths.Runner, direct), runCts.Token);
        }
        catch (Exception ex)
        {
            code = -1;
            logQueue.Enqueue("ERROR: " + ex.Message);
        }
        FlushLog();

        try
        {
            lastReportDir = ReportWriter.Write(new RunReport
            {
                Recipe = r, InputPath = input, OutputDir = output, Settings = settings, Inputs = inputs,
                Log = runner.Log, ExitCode = code, Cancelled = runner.Cancelled, Direct = direct, Error = runner.LastError,
                SourceCommit = runner.SourceCommit, Started = started, Finished = DateTime.Now,
            }, paths);
            lastReportRecipe = r.Id;
        }
        catch (Exception ex) { AppendLog("Couldn't write the report: " + ex.Message); }

        SetRunning(false);
        Progress.IsIndeterminate = false;
        if (runner.Cancelled)
        {
            Progress.Value = 0;
            SetStatus("Cancelled.", Gray);
        }
        else if (code == 0)
        {
            Progress.Value = 100;
            SetStatus($"Done! Your files are in {output}", Green);
            UpToDate.Remember(store, r, output, plan, runner.Published, DateTime.Now - started);
            var size = await Cleanup.MeasureAsync(r, direct);
            var setup = UpToDate.SettingsProgram(r, output);
            var answer = IsLoaded ? KeepDialog.Ask(r.Name, size, direct, this, hasSettings: setup != null) : default;
            if (answer.OpenSettings && setup != null) GameSettings.Open(setup, wait: false);
            if (answer.Delete)
            {
                SetRunning(true);
                CancelButton.IsEnabled = false;
                SetStatus("Deleting the build files…", Ink);
                bool freed = await Cleanup.FreeAsync(r, direct);
                UpToDate.ForgetBuildFiles(store, r, direct);
                SetRunning(false);
                SetStatus($"Done! Your files are in {output}\n"
                          + (freed ? "The build files were deleted." : "Some build files couldn't be deleted. Another program may still be using them."), Green);
            }
        }
        else
        {
            SetStatus((runner.LastError ?? $"The build failed (exit code {code}).")
                      + "\nClick 'Save bug report' and send the zip file to whoever made this recipe.", Red);
        }
        SaveReportButton.IsEnabled = lastReportDir != null;
        UpdateChecks();
    }

    void SetStatus(string text, Brush color)
    {
        StatusText.Text = text;
        StatusText.Foreground = color;
        StatusText.Tag = "set"; // keep this message instead of the default hints
    }

    void SetRunning(bool value)
    {
        running = value;
        TopPanel.IsEnabled = !value;
        CancelButton.IsEnabled = value;
        UpdateButton.IsEnabled = !value;
        RunButton.IsEnabled = false;
        RunButton.Content = value ? "Running…" : "▶  Run";
    }

    void Cancel_Click(object sender, RoutedEventArgs e)
    {
        runCts?.Cancel();
        CancelButton.IsEnabled = false;
        SetStatus("Stopping…", Gray);
    }

    void GameSettings_Click(object sender, RoutedEventArgs e)
    {
        if (recipe == null) return;
        var dir = OutputBox.Text.Trim();
        var exe = dir.Length > 0 ? UpToDate.SettingsProgram(recipe, dir) : null;
        if (exe != null) GameSettings.Open(exe, wait: false);
        else MessageBox.Show(this, "The game isn't in the output folder yet. Run the build first.", "Recomp Cook");
    }

    void OpenOutput_Click(object sender, RoutedEventArgs e)
    {
        var dir = OutputBox.Text.Trim();
        if (Directory.Exists(dir)) Process.Start("explorer.exe", $"\"{dir}\"");
        else MessageBox.Show(this, "The output folder doesn't exist yet.", "Recomp Cook");
    }

    void SaveReport_Click(object sender, RoutedEventArgs e)
    {
        if (lastReportDir == null) return;
        try
        {
            var zip = ReportWriter.ZipToDesktop(lastReportDir, lastReportRecipe ?? "recipe");
            Process.Start("explorer.exe", $"/select,\"{zip}\"");
            MessageBox.Show(this, $"Saved the bug report to your Desktop:\n\n{Path.GetFileName(zip)}\n\nSend this file to whoever made the recipe.",
                "Recomp Cook", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't save the report:\n\n" + ex.Message, "Recomp Cook", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ───────────── Log ─────────────

    void AppendLog(string line) => logQueue.Enqueue(line);

    void FlushLog()
    {
        if (logQueue.IsEmpty) return;
        var sb = new StringBuilder();
        while (logQueue.TryDequeue(out var l)) sb.Append(l).Append('\n');
        LogBox.AppendText(sb.ToString());
        if (LogBox.Text.Length > 600_000) LogBox.Text = LogBox.Text[^300_000..]; // full log is in the report
        LogBox.ScrollToEnd();
    }

    // ───────────── Drag & drop ─────────────

    static string? SinglePath(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } a ? a[0] : null;

    void Window_DragOver(object sender, DragEventArgs e)
    {
        var p = SinglePath(e);
        bool ok = !running && p != null && RecipeStore.LooksLikeRecipe(p);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    void Window_DragLeave(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;

    async void Window_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        var p = SinglePath(e);
        if (running || p == null || !RecipeStore.LooksLikeRecipe(p)) return;
        await ImportRecipeAsync(p);
    }

    /// <summary>The game file box takes a file when the recipe asks for one; otherwise both boxes take a folder.</summary>
    bool CanDropPath(object box, string? p) =>
        p != null && (box == InputBox && recipe is { PicksFile: true }
            ? File.Exists(p) && !RecipeStore.LooksLikeRecipe(p)
            : Directory.Exists(p));

    void PathBox_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (!CanDropPath(sender, SinglePath(e))) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    void PathBox_PreviewDrop(object sender, DragEventArgs e)
    {
        var p = SinglePath(e);
        if (!CanDropPath(sender, p)) return;
        ((TextBox)sender).Text = p;
        e.Handled = true;
    }

    // ───────────── Closing ─────────────

    void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!running || recipe == null) return;
        if (MessageBox.Show(this, "A build is still running. Stop it and close?", "Recomp Cook",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        runCts?.Cancel();
        BuildRunner.KillContainer(recipe.ContainerName);
    }
}
