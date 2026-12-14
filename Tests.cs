using System;
using System.IO;
using System.Reflection;
using System.Xml;

internal static class Tests
{
    private const string PullUrl = "https://github.com/owner/repo/pull/1";
    private const string Timestamp = "2026-01-01T00:00:00Z";
    private static string directory;

    private static void Main(string[] args)
    {
        if (args.Length != 0)
        {
            Environment.ExitCode = FakeGh(args);
            return;
        }

        directory = Path.Combine(Path.GetTempPath(), "PRAlert-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        int failures = 0;
        try
        {
            foreach (Action test in new Action[] {
                CliProcess, SettingsRecovery, PullTransitions, PaginationPreservesCheckpoint,
                FeedbackDeduplication, ToastProtocolPayload
            })
            {
                try { test(); Console.WriteLine("PASS " + test.Method.Name); }
                catch (Exception ex)
                {
                    failures++;
                    Console.Error.WriteLine("FAIL " + test.Method.Name + ": " + ex);
                }
            }
        }
        finally { Directory.Delete(directory, true); }
        Environment.ExitCode = failures == 0 ? 0 : 1;
    }

    private static int FakeGh(string[] args)
    {
        if (Environment.GetEnvironmentVariable("GH_HOST") != "github.com" ||
            Environment.GetEnvironmentVariable("GH_PROMPT_DISABLED") != "1")
            return 2;
        switch (args[0])
        {
            case "search":
                if (Array.IndexOf(args, "--draft=false") < 0) return 2;
                Console.WriteLine(PullUrl);
                return 0;
            case "api": Console.WriteLine("HTTP/2.0 304 Not Modified"); return 1;
            case "pr": Console.Error.WriteLine("no required checks reported on the 'test' branch"); return 1;
            default: Console.Error.WriteLine("HTTP 401: Requires authentication"); return 4;
        }
    }

    private static void CliProcess()
    {
        string gh = Path.Combine(directory, "gh.exe");
        File.Copy(Assembly.GetExecutingAssembly().Location, gh);
        Require(PRAlert.FindGh(null, new[] { directory }) == gh, "installation fallback was ignored");
        Require(PRAlert.FindGh("\"" + directory + "\"", new string[0]) == gh, "quoted PATH was ignored");
        string path = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", directory);
            Require(PRAlert.Fetch().SetEquals(new[] { PullUrl }), "review queue did not request and parse non-draft pull requests");
            Require(PRAlert.RunGh("api --include notifications").StartsWith("HTTP/2.0 304"), "304 was rejected");
            Require(PRAlert.RunGh("pr checks --required") == "[]", "missing checks were rejected");
            try { PRAlert.RunGh("failure"); }
            catch (InvalidOperationException ex)
            {
                Require(ex.Message.Contains("gh auth status") && ex.Message.Contains("401"), "missing authentication details");
                return;
            }
            throw new Exception("CLI failure was accepted");
        }
        finally { Environment.SetEnvironmentVariable("PATH", path); }
    }

    private static void SettingsRecovery()
    {
        string file = Path.Combine(directory, "alerts.json");
        string legacy = Path.Combine(directory, "feedback-enabled.txt");
        File.WriteAllText(legacy, Timestamp);
        Require(AlertOptions.Load(file, legacy).FeedbackSince == Timestamp, "legacy setting was lost");
        File.WriteAllText(file, "{broken");
        Require(AlertOptions.Load(file, legacy).FeedbackSince == null, "malformed settings revived an old option");
        File.WriteAllText(file, "{\"FeedbackSince\":\"bad\",\"ReadySince\":\"" + Timestamp + "\"}");
        var options = AlertOptions.Load(file, legacy);
        Require(options.FeedbackSince == null && options.ReadySince == Timestamp, "valid options were discarded");
    }

    private static string Page(string status, string rollup, bool more, string cursor)
    {
        return "{\"nodes\":[{\"url\":\"" + PullUrl + "\",\"headRefOid\":\"head\",\"mergeable\":\"MERGEABLE\"," +
            "\"mergeStateStatus\":\"" + status + "\",\"reviewDecision\":\"APPROVED\"," +
            "\"commits\":{\"nodes\":[{\"commit\":{\"statusCheckRollup\":{\"state\":\"" + rollup + "\"}}}]}}]," +
            "\"pageInfo\":{\"hasNextPage\":" + (more ? "true" : "false") + ",\"endCursor\":\"" + cursor + "\"}}";
    }

    private static void PullTransitions()
    {
        string file = Path.Combine(directory, "pulls.json");
        File.WriteAllText(file, "not json");
        var options = new AlertOptions { FailuresSince = Timestamp, ReadySince = Timestamp };
        string page = Page("BLOCKED", "SUCCESS", false, "");
        Func<string, string> run = command => command.StartsWith("pr checks")
            ? "[{\"bucket\":\"fail\",\"name\":\"build\"}]" : page;
        var polls = new PullAlerts(file, options, run);
        Require(polls.Poll().Count == 0, "baseline emitted an alert");
        page = Page("UNSTABLE", "FAILURE", false, "");
        var failures = polls.Poll();
        Require(failures.Count == 1 && failures[0].Url == PullUrl + "/checks", "required check was missed");
        polls = new PullAlerts(file, options, run);
        Require(polls.Poll().Count == 0, "failure was repeated after restart");
        page = Page("CLEAN", "SUCCESS", false, "");
        Require(polls.Poll().Count == 1, "ready transition was missed");
        page = Page("UNKNOWN", "SUCCESS", false, "");
        Require(polls.Poll().Count == 0, "unknown status emitted an alert");
        page = Page("CLEAN", "SUCCESS", false, "");
        Require(polls.Poll().Count == 0, "unknown status caused duplicate ready alert");
    }

    private static void PaginationPreservesCheckpoint()
    {
        string file = Path.Combine(directory, "pages.json");
        var options = new AlertOptions { ReadySince = Timestamp };
        int calls = 0;
        var polls = new PullAlerts(file, options, command =>
        {
            if (calls++ % 2 == 0) return Page("CLEAN", "SUCCESS", true, "cursor=");
            Require(command.EndsWith("-f cursor=cursor="), "next page did not receive its cursor");
            return "{\"nodes\":[],\"pageInfo\":{\"hasNextPage\":false}}";
        });
        polls.Poll();
        Require(calls == 2, "pagination did not terminate");
        string saved = File.ReadAllText(file);
        polls = new PullAlerts(file, options, command => Page("BLOCKED", "SUCCESS", true, "repeated"));
        try { polls.Poll(); }
        catch (InvalidDataException)
        {
            Require(File.ReadAllText(file) == saved, "partial poll replaced the checkpoint");
            return;
        }
        throw new Exception("repeated cursor was accepted");
    }

    private static void FeedbackDeduplication()
    {
        string file = Path.Combine(directory, "feedback.json");
        string when = DateTime.UtcNow.ToString("o");
        string start = DateTime.UtcNow.AddMinutes(-1).ToString("o");
        const string ok = "HTTP/2.0 200 OK\r\n\r\n";
        Func<string, string> run = command =>
        {
            if (command.StartsWith("api user")) return "me";
            if (command.Contains("notifications?")) return ok + "[{\"updated_at\":\"" + when +
                "\",\"subject\":{\"type\":\"PullRequest\",\"url\":\"https://api.github.com/repos/owner/repo/pulls/1\"}}]";
            if (command.EndsWith("/pulls/1")) return ok + "{\"state\":\"open\",\"user\":{\"login\":\"me\"}}";
            if (command.Contains("/issues/1/comments")) return ok + "[{\"created_at\":\"" + when +
                "\",\"user\":{\"login\":\"reviewer\"},\"body\":\"Hey @me\",\"html_url\":\"" + PullUrl + "#issuecomment-1\"}]";
            return ok + "[]";
        };
        var notices = new Feedback(file, start, start, run).Poll();
        Require(notices.Count == 1 && notices[0].Label.Contains("mentioned you"), "comment and mention were not combined");
        Require(new Feedback(file, start, start, run).Poll().Count == 0, "feedback repeated after restart");
    }

    private static void ToastProtocolPayload()
    {
        var xml = new XmlDocument();
        string link = PullUrl + "?a=1&b=2";
        xml.LoadXml(Toasts.Payload("A & B", "<review>", link));
        Require(xml.DocumentElement.GetAttribute("activationType") == "protocol", "wrong activation type");
        Require(xml.DocumentElement.GetAttribute("launch") == link, "toast target was altered");
        Require(xml.SelectSingleNode("//text[2]").InnerText == "<review>", "toast text was altered");
        try { Toasts.Payload("Title", "Body", "file:///C:/Windows"); }
        catch (ArgumentException) { return; }
        throw new Exception("non-HTTPS target was accepted");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
