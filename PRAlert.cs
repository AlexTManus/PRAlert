using Microsoft.Win32;
using System.Reflection;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("PR Alert")]
[assembly: AssemblyProduct("PR Alert")]
[assembly: AssemblyVersion("1.0.2.0")]
[assembly: AssemblyInformationalVersion("1.0.2")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("PRAlert.Tests")]

internal sealed class PRAlert : ApplicationContext
{
    private const string Queue = "https://github.com/pulls/review-requested";
    private readonly NotifyIcon icon = new NotifyIcon();
    private readonly ToolStripMenuItem status = new ToolStripMenuItem("Checking GitHub...");
    private readonly ToolStripMenuItem check = new ToolStripMenuItem("Check now");
    private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    private readonly BackgroundWorker worker = new BackgroundWorker();
    private readonly string cache = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "GhReviewTray", "requests.txt");
    private readonly string intervalFile;
    private HashSet<string> previous;
    private readonly BackgroundWorker feedbackWorker = new BackgroundWorker();
    private readonly ToolStripMenuItem feedbackMenu = new ToolStripMenuItem("PR feedback");
    private readonly string optionsFile;
    private AlertOptions options;
    private readonly BackgroundWorker pullWorker = new BackgroundWorker();
    private readonly ToolStripMenuItem pullMenu = new ToolStripMenuItem("My PR alerts");
    private PullAlerts pulls, activePulls;
    private Feedback feedback;
    private Feedback activeFeedback;
    private string balloonTarget = Queue;
    private string error;
    private bool pollFailed;
    private bool cacheDirty;
    private bool exiting;

    [STAThread]
    private static void Main()
    {
        bool first;
        using (var mutex = new Mutex(true, @"Local\GhReviewTray", out first))
        {
            if (!first) return;
            Application.EnableVisualStyles();
            Application.Run(new PRAlert());
        }
    }

    internal static bool IsPr(string value)
    {
        return Regex.IsMatch(value, @"\Ahttps://github\.com/[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+/pull/[1-9][0-9]*\z");
    }

    private PRAlert()
    {
        try { if (File.Exists(cache)) previous = new HashSet<string>(File.ReadAllLines(cache)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        intervalFile = Path.Combine(Path.GetDirectoryName(cache), "interval-seconds.txt");
        string directory = Path.GetDirectoryName(cache);
        optionsFile = Path.Combine(directory,"alerts.json");
        string legacy = Path.Combine(directory,"feedback-enabled.txt");
        options = AlertOptions.Load(optionsFile, legacy);
        ConfigureAlerts(options);
        pullWorker.DoWork += delegate(object sender, DoWorkEventArgs e) { e.Result = ((PullAlerts)e.Argument).Poll(); };
        pullWorker.RunWorkerCompleted += delegate(object sender, RunWorkerCompletedEventArgs e) {
            if (!exiting && activePulls == pulls && pulls != null) ShowResults(pullMenu,"My PR alerts",e);
        };
        feedbackWorker.DoWork += delegate(object sender, DoWorkEventArgs e) {
            e.Result = ((Feedback)e.Argument).Poll();
        };
        feedbackWorker.RunWorkerCompleted += FeedbackComplete;
        var menu = new ContextMenuStrip();
        menu.Items.Add(status);
        status.Click += delegate { if (error != null) MessageBox.Show(error, "PR Alert"); };
        menu.Items.Add("Open review requests", null, delegate { Open(Queue); });
        menu.Items.Add(feedbackMenu);
        menu.Items.Add(pullMenu);
        pullMenu.Visible = pulls != null;
        feedbackMenu.Visible = feedback != null;
        menu.Items.Add(check);
        check.Click += delegate { Poll(); };
        menu.Items.Add("Settings...", null, delegate { EditSettings(); });
        menu.Items.Add("Exit", null, delegate { ExitThread(); });
        icon.ContextMenuStrip = menu;
        icon.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        icon.Text = "PR Alert";
        icon.BalloonTipClicked += delegate { Open(balloonTarget); };
        icon.DoubleClick += delegate { Open(Queue); };
        icon.Visible = true;
        worker.DoWork += delegate(object sender, DoWorkEventArgs e) { e.Result = Fetch(); };
        worker.RunWorkerCompleted += Complete;
        timer.Interval = ReadInterval(intervalFile) * 1000;
        timer.Tick += delegate { Poll(); };
        timer.Start();
        Poll();
    }

    private const int DefaultSeconds = 60;
    private const int MinimumSeconds = 60;
    private const int MaximumSeconds = 3600;

    private static int ReadInterval(string path)
    {
        try
        {
            int seconds;
            if (File.Exists(path) && int.TryParse(File.ReadAllText(path), out seconds)
                && seconds <= MaximumSeconds)
            {
                if (seconds >= MinimumSeconds) return seconds;
                File.WriteAllText(path + ".tmp", MinimumSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
                File.Replace(path + ".tmp", path, null);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return DefaultSeconds;
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupName = "PR Alert";

    private static string ReadStartupCommand()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            return key == null ? null : key.GetValue(StartupName) as string;
    }

    private static void SetStartupCommand(string command)
    {
        if (command == null)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                if (key != null) key.DeleteValue(StartupName, false);
        }
        else
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                key.SetValue(StartupName, command, RegistryValueKind.String);
        }
    }

    private void EditSettings()
    {
        using (var dialog = new Form())
        {
            dialog.Text = "PR Alert settings";
            dialog.Icon = icon.Icon;
            dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
            dialog.StartPosition = FormStartPosition.CenterScreen;
            dialog.MinimizeBox = false;
            dialog.MaximizeBox = false;
            dialog.AutoScaleMode = AutoScaleMode.Font;
            dialog.AutoSize = true;
            dialog.AutoSizeMode = AutoSizeMode.GrowAndShrink;

            var layout = new TableLayoutPanel { AutoSize = true, Padding = new Padding(12), ColumnCount = 2 };
            layout.Controls.Add(new Label { Text = "&Check interval (seconds)", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
            var interval = new NumericUpDown {
                Minimum = MinimumSeconds, Maximum = MaximumSeconds,
                Value = timer.Interval / 1000, Width = 80
            };
            layout.Controls.Add(interval, 1, 0);
            var startup = new CheckBox { Text = "Start with &Windows", AutoSize = true };
            string oldCommand = null;
            try
            {
                oldCommand = ReadStartupCommand();
                startup.Checked = oldCommand != null;
            }
            catch (UnauthorizedAccessException) { startup.Enabled = false; }
            catch (System.Security.SecurityException) { startup.Enabled = false; }
            catch (IOException) { startup.Enabled = false; }
            if (!startup.Enabled) startup.Text += " (unavailable)";
            layout.Controls.Add(startup, 0, 1);
            layout.SetColumnSpan(startup, 2);
            var group = new GroupBox { Text = "Pull request alerts", AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill, Padding = new Padding(10) };
            var choices = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill };
            var notifyFeedback = AlertChoice("Feedback on PRs I own or have reviewed", options.FeedbackSince);
            var mentions = AlertChoice("Direct @mentions on pull requests", options.MentionsSince);
            var failures = AlertChoice("Required checks fail on my PRs", options.FailuresSince);
            var ready = AlertChoice("My PR becomes ready to merge", options.ReadySince);
            choices.Controls.AddRange(new Control[] { notifyFeedback, mentions, failures, ready });
            group.Controls.Add(choices);
            layout.Controls.Add(group, 0, 2);
            layout.SetColumnSpan(group, 2);
            var buttons = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(0, 12, 0, 0) };
            var save = new Button { Text = "Save", AutoSize = true };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
            buttons.Controls.Add(save);
            buttons.Controls.Add(cancel);
            layout.Controls.Add(buttons, 0, 3);
            layout.SetColumnSpan(buttons, 2);
            dialog.Controls.Add(layout);
            dialog.AcceptButton = save;
            dialog.CancelButton = cancel;
            save.Click += delegate {
                int seconds = Math.Max(MinimumSeconds, (int)interval.Value);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(intervalFile));
                    File.WriteAllText(intervalFile + ".tmp", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (File.Exists(intervalFile)) File.Replace(intervalFile + ".tmp", intervalFile, null);
                    else File.Move(intervalFile + ".tmp", intervalFile);
                    timer.Interval = seconds * 1000;
                    string command = startup.Checked ? "\"" + Application.ExecutablePath + "\"" : null;
                    if (startup.Enabled && !String.Equals(oldCommand, command, StringComparison.OrdinalIgnoreCase))
                        SetStartupCommand(command);
                    var updated = new AlertOptions {
                        FeedbackSince = AlertOptions.Toggle(options.FeedbackSince,notifyFeedback.Checked),
                        MentionsSince = AlertOptions.Toggle(options.MentionsSince,mentions.Checked),
                        FailuresSince = AlertOptions.Toggle(options.FailuresSince,failures.Checked),
                        ReadySince = AlertOptions.Toggle(options.ReadySince,ready.Checked)
                    };
                    AlertOptions.Save(optionsFile,updated);
                    ConfigureAlerts(updated);
                    PollFeedback();
                    dialog.DialogResult = DialogResult.OK;
                }
                catch (System.Security.SecurityException ex) { MessageBox.Show(dialog, ex.Message, "Could not save settings"); }
                catch (IOException ex) { MessageBox.Show(dialog, ex.Message, "Could not save settings"); }
                catch (UnauthorizedAccessException ex) { MessageBox.Show(dialog, ex.Message, "Could not save settings"); }
            };
            dialog.ShowDialog();
        }
    }

    private void Poll()
    {
        if (exiting) return;
        PollFeedback();
        if (worker.IsBusy) return;
        check.Enabled = false;
        worker.RunWorkerAsync();
    }

    private static CheckBox AlertChoice(string text, string since)
    {
        return new CheckBox { Text = text, AutoSize = true, Checked = since != null };
    }

    private void ConfigureAlerts(AlertOptions updated)
    {
        string directory = Path.GetDirectoryName(cache);
        if (feedback == null || options.FeedbackSince != updated.FeedbackSince || options.MentionsSince != updated.MentionsSince)
        {
            feedback = updated.FeedbackSince == null && updated.MentionsSince == null ? null :
                new Feedback(Path.Combine(directory,"feedback-state.json"),updated.FeedbackSince,updated.MentionsSince,RunGh);
            feedbackMenu.Visible = feedback != null;
            feedbackMenu.DropDownItems.Clear();
            feedbackMenu.Text = "PR feedback";
        }
        if (pulls == null || options.ReadySince != updated.ReadySince || options.FailuresSince != updated.FailuresSince)
        {
            pulls = updated.ReadySince == null && updated.FailuresSince == null ? null :
                new PullAlerts(Path.Combine(directory,"pull-alert-state.json"),updated,RunGh);
            pullMenu.Visible = pulls != null;
            pullMenu.DropDownItems.Clear();
            pullMenu.Text = "My PR alerts";
        }
        options = updated;
    }

    private void PollFeedback()
    {
        if (pulls != null && !pullWorker.IsBusy)
        {
            activePulls = pulls;
            pullWorker.RunWorkerAsync(pulls);
        }
        if (feedback == null || feedbackWorker.IsBusy || DateTime.UtcNow < feedback.NextCheck) return;
        activeFeedback = feedback;
        feedbackWorker.RunWorkerAsync(activeFeedback);
    }

    private void FeedbackComplete(object sender, RunWorkerCompletedEventArgs e)
    {
        if (exiting || activeFeedback != feedback || feedback == null) return;
        ShowResults(feedbackMenu,"PR feedback",e);
    }

    private void ShowResults(ToolStripMenuItem menu, string category, RunWorkerCompletedEventArgs e)
    {
        if (e.Error != null)
        {
            menu.Text = category + " - check failed";
            menu.ToolTipText = e.Error.Message;
            if (menu.DropDownItems.Count == 0 || menu.DropDownItems[0].Name != "error")
            {
                var details = new ToolStripMenuItem("Show error details") { Name = "error" };
                details.Click += delegate { MessageBox.Show(menu.ToolTipText, category); };
                menu.DropDownItems.Insert(0, details);
            }
            return;
        }
        menu.Text = category;
        menu.ToolTipText = "";
        menu.DropDownItems.RemoveByKey("error");
        var notices = (List<Feedback.Notice>)e.Result;
        if (notices.Count == 0) return;
        foreach (var notice in notices)
        {
            string url = notice.Url;
            menu.DropDownItems.Insert(0, new ToolStripMenuItem(notice.Label,null,delegate { Open(url); }));
            if (menu.DropDownItems.Count > 20) menu.DropDownItems.RemoveAt(20);
        }
        string target = notices.Count == 1 ? notices[0].Url : "https://github.com/notifications";
        Notify(target, category, notices.Count == 1 ? notices[0].Label :
            notices.Count + " new items. See " + category + " in the tray menu.", ToolTipIcon.Info);
    }

    internal static HashSet<string> Fetch()
    {
        string output = RunGh("search prs --review-requested=@me --state=open --draft=false --limit 1000 --json url --jq .[].url");
        var urls = new HashSet<string>(output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
        if (!urls.All(IsPr)) throw new InvalidDataException("Unexpected output from gh. Previous results were kept.");
        return urls;
    }

    internal static string FindGh(string path, IEnumerable<string> installDirectories)
    {
        return (path ?? "").Split(Path.PathSeparator)
            .Select(p => Environment.ExpandEnvironmentVariables(p.Trim().Trim(new char[] { '"' })))
            .Concat(installDirectories)
            .Where(p => Path.IsPathRooted(p))
            .Select(p => Path.Combine(p, "gh.exe")).FirstOrDefault(File.Exists);
    }

    internal static string RunGh(string arguments)
    {
        string gh = FindGh(Environment.GetEnvironmentVariable("PATH"), new[] {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GitHub CLI"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "GitHub CLI")
        });
        if (gh == null) throw new InvalidOperationException("Install GitHub CLI and restart PR Alert so it can find gh.exe on PATH.");
        var info = new ProcessStartInfo(gh, arguments);
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.EnvironmentVariables["GH_PROMPT_DISABLED"] = "1";
        info.EnvironmentVariables["GH_NO_UPDATE_NOTIFIER"] = "1";
        info.EnvironmentVariables["GH_NO_EXTENSION_UPDATE_NOTIFIER"] = "1";
        info.EnvironmentVariables["GH_HOST"] = "github.com";
        info.StandardOutputEncoding = Encoding.UTF8;
        info.StandardErrorEncoding = Encoding.UTF8;
        var result = new StringBuilder();
        var errors = new StringBuilder();
        using (var p = new Process { StartInfo = info })
        {
            p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e) {
                if (e.Data != null) result.AppendLine(e.Data);
            };
            p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e) {
                if (e.Data != null) errors.AppendLine(e.Data);
            };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(45000))
            {
                try { p.Kill(); } catch (InvalidOperationException) { }
                throw new TimeoutException("GitHub CLI timed out. Will retry automatically.");
            }
            p.WaitForExit(); // Drain both redirected streams before reading the result.
            if (p.ExitCode != 0 && arguments.StartsWith("pr checks ",StringComparison.Ordinal) &&
                Regex.IsMatch(errors.ToString(), @"(?m)^no (required )?checks reported on the '"))
                return "[]";
            if (p.ExitCode != 0 && !(arguments.StartsWith("api --include ", StringComparison.Ordinal) &&
                Regex.IsMatch(result.ToString(), @"\AHTTP/\S+ (304|404)\b"))) throw new InvalidOperationException("GitHub CLI failed. Check gh auth status.\r\n" + errors.ToString().Trim());
        }
        return result.ToString();
    }

    private void Notify(string url, string title, string body, ToolTipIcon fallbackIcon)
    {
        try { Toasts.Show(title, body, url); }
        catch (Exception ex)
        {
            // Keep delivering alerts when the user's Start menu or toast API is unavailable.
            Trace.TraceWarning("Windows toast delivery failed: {0}", ex.Message);
            balloonTarget = url;
            icon.ShowBalloonTip(8000, title, body, fallbackIcon);
        }
    }

    private static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Win32Exception e) { MessageBox.Show(e.Message, "PR Alert"); }
    }

    private void Complete(object sender, RunWorkerCompletedEventArgs e)
    {
        if (exiting) return;
        check.Enabled = true;
        if (e.Error != null)
        {
            if (!pollFailed)
            {
                Notify(Queue, "PR Alert could not check GitHub",
                    "Right-click the tray icon and select the status for details.", ToolTipIcon.Warning);
            }
            pollFailed = true;
            error = e.Error.Message;
            status.Text = "Check failed - click for details";
            icon.Text = "PR Alert - check failed";
            return;
        }
        bool recovered = pollFailed;
        pollFailed = false;
        error = null;
        var current = (HashSet<string>)e.Result;
        var added = current.Except(previous ?? new HashSet<string>()).ToArray();
        status.Text = current.Count + " pending - checked " + DateTime.Now.ToShortTimeString();
        icon.Text = "PR Alert - " + current.Count + " pending";
        if (added.Length > 0)
        {
            string target = added.Length == 1 ? added[0] : Queue;
            string body = added.Length == 1 ? new Uri(target).AbsolutePath.TrimStart(new char[] { '/' }).Replace("/pull/", " #")
                : added.Length + " PRs are waiting for your review. Click to open the queue.";
            string title = recovered ? "GitHub connection restored - review requested" : "GitHub review requested";
            Notify(target, title, body, ToolTipIcon.Info);
        }
        else if (recovered)
        {
            Notify(Queue, "GitHub connection restored", "PR Alert is checking for reviews again.", ToolTipIcon.Info);
        }
        cacheDirty = cacheDirty || previous == null || !previous.SetEquals(current);
        previous = current;
        if (cacheDirty)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cache));
                File.WriteAllLines(cache + ".tmp", current.ToArray());
                if (File.Exists(cache)) File.Replace(cache + ".tmp", cache, null);
                else File.Move(cache + ".tmp", cache);
                cacheDirty = false;
            }
            catch (IOException ex) { CacheError(ex); }
            catch (UnauthorizedAccessException ex) { CacheError(ex); }
        }
    }

    private void CacheError(Exception e)
    {
        error = "Unable to save the pending list. Alerts may repeat after restart.\r\n" + e.Message;
        status.Text += " - cache error (details)";
    }

    protected override void ExitThreadCore()
    {
        exiting = true;
        timer.Dispose();
        icon.Visible = false;
        icon.Dispose();
        base.ExitThreadCore();
    }
}
