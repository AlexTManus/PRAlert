using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

// Timestamps give each option an independent baseline when it is enabled.
internal sealed class AlertOptions
{
    public string FeedbackSince { get; set; }
    public string MentionsSince { get; set; }
    public string FailuresSince { get; set; }
    public string ReadySince { get; set; }

    public static string Toggle(string current, bool enabled)
    {
        return enabled ? current ?? DateTime.UtcNow.ToString("o") : null;
    }

    internal static AlertOptions Load(string file, string legacy)
    {
        var serializer = new JavaScriptSerializer();
        var options = Read<AlertOptions>(file, serializer) ?? new AlertOptions
        {
            FeedbackSince = !File.Exists(file) && File.Exists(legacy) ? File.ReadAllText(legacy) : null
        };
        options.FeedbackSince = ValidDate(options.FeedbackSince);
        options.MentionsSince = ValidDate(options.MentionsSince);
        options.FailuresSince = ValidDate(options.FailuresSince);
        options.ReadySince = ValidDate(options.ReadySince);
        return options;
    }

    private static string ValidDate(string value)
    {
        DateTime timestamp;
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out timestamp)
            ? value : null;
    }

    internal static T Read<T>(string file, JavaScriptSerializer serializer) where T : class
    {
        if (!File.Exists(file)) return null;
        string contents = File.ReadAllText(file);
        try { return serializer.Deserialize<T>(contents); }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    public static void Save(string file, object value)
    {
        File.WriteAllText(file + ".tmp", new JavaScriptSerializer().Serialize(value));
        if (File.Exists(file)) File.Replace(file + ".tmp", file, null);
        else File.Move(file + ".tmp", file);
    }
}

internal sealed class PullAlerts
{
    public sealed class Snapshot
    {
        public string FailuresSince { get; set; }
        public string ReadySince { get; set; }
        public Dictionary<string,bool> Ready { get; set; }
        public Dictionary<string,bool> Failures { get; set; }
    }
    private sealed class PageInfo { public bool hasNextPage { get; set; } public string endCursor { get; set; } }
    private sealed class Pull {
        public string url { get; set; } public string headRefOid { get; set; }
        public bool isDraft { get; set; } public string mergeable { get; set; }
        public string mergeStateStatus { get; set; } public string reviewDecision { get; set; }
        public CommitList commits { get; set; }
    }
    private sealed class CommitList { public CommitNode[] nodes { get; set; } }
    private sealed class CommitNode { public Commit commit { get; set; } }
    private sealed class Commit { public Rollup statusCheckRollup { get; set; } }
    private sealed class Rollup { public string state { get; set; } }
    private sealed class Page { public Pull[] nodes { get; set; } public PageInfo pageInfo { get; set; } }
    private sealed class Check {
        public string name { get; set; } public string workflow { get; set; }
        public string bucket { get; set; } public string link { get; set; }
    }
    private readonly string file;
    private readonly AlertOptions options;
    private readonly Func<string,string> run;
    private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
    private Snapshot previous;

    internal PullAlerts(string file, AlertOptions options, Func<string,string> run)
    {
        this.file = file; this.options = options; this.run = run;
    }

    internal List<Feedback.Notice> Poll()
    {
        if (previous == null) previous = AlertOptions.Read<Snapshot>(file, json);
        bool notifyReady = previous != null && previous.Ready != null && options.ReadySince == previous.ReadySince;
        bool notifyFailures = previous != null && previous.Failures != null && options.FailuresSince == previous.FailuresSince;
        var next = new Snapshot { ReadySince = options.ReadySince, FailuresSince = options.FailuresSince,
            Ready = new Dictionary<string,bool>(), Failures = new Dictionary<string,bool>() };
        var notices = new List<Feedback.Notice>();
        string fields = "url headRefOid isDraft mergeable mergeStateStatus reviewDecision";
        if (options.FailuresSince != null) fields += " commits(last:1){nodes{commit{statusCheckRollup{state}}}}";
        string query = "query($cursor:String){viewer{pullRequests(states:OPEN,first:50,after:$cursor){nodes{" + fields +
            "} pageInfo{hasNextPage endCursor}}}}";
        string cursor = null;
        var cursors = new HashSet<string>();
        do
        {
            string args = "api graphql -f query=\"" + query + "\" --jq .data.viewer.pullRequests";
            if (cursor != null) args += " -f cursor=" + cursor;
            var page = json.Deserialize<Page>(run(args));
            if (page == null || page.nodes == null || page.pageInfo == null)
                throw new InvalidDataException("GitHub returned an incomplete pull request page.");
            foreach (var pr in page.nodes)
            {
                if (!PRAlert.IsPr(pr.url)) throw new InvalidDataException("Unexpected pull request URL.");
                string label = pr.url.Substring("https://github.com/".Length).Replace("/pull/", " #");
                var rollup = pr.commits == null || pr.commits.nodes.Length == 0 ? null :
                    pr.commits.nodes[0].commit.statusCheckRollup;
                bool verifyUnstable = options.ReadySince != null && !pr.isDraft && pr.mergeStateStatus == "UNSTABLE";
                bool inspectFailures = options.FailuresSince != null && rollup != null && rollup.state != "SUCCESS";
                var checks = new List<Check>();
                if (verifyUnstable || inspectFailures)
                    checks = json.Deserialize<List<Check>>(run("pr checks " + pr.url + " --required --json bucket,name,workflow,link"));
                if (options.ReadySince != null)
                {
                    bool wasReady = notifyReady && previous.Ready.ContainsKey(pr.url) && previous.Ready[pr.url];
                    bool passing = pr.mergeStateStatus == "CLEAN" || pr.mergeStateStatus == "HAS_HOOKS" ||
                        (verifyUnstable && checks.All(c => c.bucket == "pass" || c.bucket == "skipping"));
                    bool ready = !pr.isDraft && pr.mergeable == "MERGEABLE" && passing
                        && (String.IsNullOrEmpty(pr.reviewDecision) || pr.reviewDecision == "APPROVED");
                    bool unknown = !pr.isDraft && (pr.mergeable == "UNKNOWN" || pr.mergeStateStatus == "UNKNOWN");
                    next.Ready[pr.url] = ready || (unknown && wasReady);
                    if (ready && notifyReady && !wasReady)
                        notices.Add(new Feedback.Notice { Url = pr.url, Label = "Ready to merge: " + label });
                }
                if (!inspectFailures) continue;
                foreach (var check in checks.Where(c => c.bucket == "fail"))
                {
                    string key = pr.url + "|" + pr.headRefOid + "|" + check.workflow + "|" + check.name;
                    if (next.Failures.ContainsKey(key)) continue;
                    next.Failures[key] = true;
                    if (!notifyFailures || previous.Failures.ContainsKey(key)) continue;
                    Uri link;
                    string target = Uri.TryCreate(check.link, UriKind.Absolute, out link) && link.Scheme == "https"
                        ? link.AbsoluteUri : pr.url + "/checks";
                    notices.Add(new Feedback.Notice { Url = target, Label = "Required check failed: " + check.name + " on " + label });
                }
            }
            if (!page.pageInfo.hasNextPage) break;
            cursor = page.pageInfo.endCursor;
            if (String.IsNullOrEmpty(cursor) || !Regex.IsMatch(cursor, @"\A[A-Za-z0-9_+/=-]+\z") || !cursors.Add(cursor))
                throw new InvalidDataException("GitHub returned an invalid pull request page cursor.");
        } while (true);
        AlertOptions.Save(file,next);
        previous = next;
        return notices;
    }
}
