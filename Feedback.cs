using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

internal sealed class Feedback
{
    internal sealed class Notice
    {
        public string Label, Url;
    }
    internal sealed class Checkpoint
    {
        public string Generation { get; set; }
        public DateTime Since { get; set; }
        public Dictionary<string, DateTime> Seen { get; set; }
    }
    private sealed class Page
    {
        public int Status;
        public string Body;
        public readonly Dictionary<string,string> Headers = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        public string Header(string key) { string value; return Headers.TryGetValue(key, out value) ? value : ""; }
    }

    private readonly Func<string,string> run;
    private readonly string file, generation;
    private readonly DateTime feedbackFrom, mentionsFrom;
    private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
    private Checkpoint state;
    private string login, validator;
    internal DateTime NextCheck { get; private set; }

    internal Feedback(string file, string feedbackSince, string mentionSince, Func<string,string> run)
    {
        this.file = file;
        feedbackFrom = feedbackSince == null ? DateTime.MaxValue : Time(feedbackSince);
        mentionsFrom = mentionSince == null ? DateTime.MaxValue : Time(mentionSince);
        generation = feedbackFrom <= mentionsFrom ? feedbackSince : mentionSince;
        this.run = run;
    }

    private Page Get(string path, string conditional)
    {
        string args = "api --include " + path;
        if (!String.IsNullOrEmpty(conditional))
            args += " -H \"If-Modified-Since: " + conditional + "\"";
        string raw = run(args).Replace("\r\n", "\n");
        int split = raw.IndexOf("\n\n", StringComparison.Ordinal);
        string[] lines = (split < 0 ? raw : raw.Substring(0, split)).Split('\n');
        var response = new Page { Status = Int32.Parse(lines[0].Split(' ')[1]),
            Body = split < 0 ? "" : raw.Substring(split + 2) };
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0) response.Headers[line.Substring(0, colon)] = line.Substring(colon + 1).Trim();
        }
        if (response.Status != 200 && response.Status != 304 && response.Status != 404)
            throw new IOException("GitHub feedback API returned HTTP " + response.Status + ".");
        return response;
    }

    private static DateTime Time(string value)
    {
        return DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    }
    private static string Text(Dictionary<string,object> item, string key)
    {
        object v;
        return item.TryGetValue(key, out v) ? Convert.ToString(v, CultureInfo.InvariantCulture) : "";
    }
    private static Dictionary<string,object> Child(Dictionary<string,object> item, string key)
    {
        object v;
        return item.TryGetValue(key,out v) ? v as Dictionary<string,object> : null;
    }
    private static string Author(Dictionary<string,object> item)
    {
        var user = Child(item,"user");
        return user == null ? "" : Text(user,"login");
    }
    private IEnumerable<Dictionary<string,object>> Rows(string path, Page first)
    {
        var page = first ?? Get(path, null);
        int number = 1;
        while (page.Status == 200)
        {
            foreach (var row in json.Deserialize<List<Dictionary<string,object>>>(page.Body)) yield return row;
            if (!page.Header("Link").Contains("rel=\"next\"")) yield break;
            page = Get(path + "&page=" + (++number), null);
        }
    }

    internal List<Notice> Poll()
    {
        var alerts = new List<Notice>();
        DateTime start = DateTime.UtcNow;
        if (start < NextCheck) return alerts;
        NextCheck = start.AddMinutes(1);
        if (login == null) login = run("api user --jq .login").Trim();
        if (state == null)
        {
            if (File.Exists(file)) state = json.Deserialize<Checkpoint>(File.ReadAllText(file));
            if (state == null)
                state = new Checkpoint { Generation = generation, Since = Time(generation), Seen = new Dictionary<string,DateTime>() };
            else if (state.Since < Time(generation)) state.Since = Time(generation);
        }
        const string inbox = "notifications?all=true&participating=true&per_page=50";
        Page first = Get(inbox, validator);
        int seconds;
        if (Int32.TryParse(first.Header("X-Poll-Interval"), out seconds) && seconds > 0)
            NextCheck = DateTime.UtcNow.AddSeconds(seconds);
        if (first.Status == 304) return alerts;
        if (first.Status != 200) throw new IOException("Cannot read the GitHub notifications inbox.");
        var seen = new Dictionary<string,DateTime>(state.Seen);
        var checkedPrs = new HashSet<string>();
        foreach (var thread in Rows(inbox,first))
        {
            if (Time(Text(thread,"updated_at")) < state.Since) break;
            var subject = Child(thread,"subject");
            if (subject == null || Text(subject,"type") != "PullRequest") continue;
            var match = Regex.Match(Text(subject,"url"), @"\Ahttps://api\.github\.com/(repos/[\w.-]+/[\w.-]+)/pulls/([0-9]+)\z");
            if (match.Success && checkedPrs.Add(match.Value))
                ReadPull(match.Groups[1].Value, match.Groups[2].Value, seen, alerts);
        }
        DateTime cutoff = start.AddMinutes(-2);
        if (cutoff < state.Since) cutoff = state.Since;
        var next = new Checkpoint { Generation = generation, Since = cutoff,
            Seen = seen.Where(p => p.Value >= cutoff).ToDictionary(p => p.Key,p => p.Value) };
        File.WriteAllText(file + ".tmp",json.Serialize(next));
        if (File.Exists(file)) File.Replace(file + ".tmp",file,null);
        else File.Move(file + ".tmp",file);
        state = next;
        DateTime parsed;
        string header = first.Header("Last-Modified");
        validator = DateTime.TryParseExact(header,"r",CultureInfo.InvariantCulture,DateTimeStyles.None,out parsed) ? header : null;
        return alerts;
    }

    private void ReadPull(string repo, string number, Dictionary<string,DateTime> seen, List<Notice> alerts)
    {
        string pull = repo + "/pulls/" + number;
        Page info = Get(pull,null);
        if (info.Status == 404) return;
        var pr = json.Deserialize<Dictionary<string,object>>(info.Body);
        bool open = Text(pr,"state") == "open";
        if (!open && mentionsFrom == DateTime.MaxValue) return;
        string web = "https://github.com/" + repo.Substring(6) + "/pull/" + number;
        var reviews = Rows(pull + "/reviews?per_page=100", null).ToList();
        DateTime from = state.Since;
        DateTime feedbackStart = open ? feedbackFrom : DateTime.MaxValue;
        if (!String.Equals(Author(pr),login,StringComparison.OrdinalIgnoreCase))
        {
            var mine = reviews.Where(r => String.Equals(Author(r),login,StringComparison.OrdinalIgnoreCase)
                && !String.IsNullOrEmpty(Text(r,"submitted_at"))).ToList();
            if (mine.Count == 0) feedbackStart = DateTime.MaxValue;
            else {
                DateTime reviewed = mine.Min(r => Time(Text(r,"submitted_at")));
                if (reviewed > feedbackStart) feedbackStart = reviewed;
            }
        }
        if (feedbackStart == DateTime.MaxValue && mentionsFrom == DateTime.MaxValue) return;
        bool bodyMention = MentionsMe(pr) && !String.Equals(Author(pr), login, StringComparison.OrdinalIgnoreCase);
        if (bodyMention && Time(Text(pr,"created_at")) >= mentionsFrom && Time(Text(pr,"created_at")) >= from && !seen.ContainsKey(web))
        {
            seen[web] = Time(Text(pr,"created_at"));
            alerts.Add(new Notice { Url = web, Label = Author(pr) + " mentioned you on " + repo.Substring(6) + " #" + number });
        }
        string since = "&since=" + from.ToString("yyyy-MM-ddTHH:mm:ssZ",CultureInfo.InvariantCulture);
        var comments = Rows(repo + "/issues/" + number + "/comments?per_page=100" + since,null)
            .Concat(Rows(pull + "/comments?per_page=100" + since,null));
        foreach (var row in reviews.Concat(comments))
        {
            string date = Text(row, row.ContainsKey("state") ? "submitted_at" : "created_at");
            string author = Author(row);
            if (date == "" || author == "" || String.Equals(author,login,StringComparison.OrdinalIgnoreCase)) continue;
            DateTime when = Time(date);
            bool mention = when >= mentionsFrom && MentionsMe(row);
            if (when < from || (when < feedbackStart && !mention)) continue;
            string link = Text(row,"html_url");
            if (!link.StartsWith(web + "#",StringComparison.OrdinalIgnoreCase)) continue;
            if (seen.ContainsKey(link)) continue;
            seen[link] = when;
            string action = "commented";
            switch (Text(row,"state").ToUpperInvariant())
            {
                case "APPROVED": action = "approved"; break;
                case "CHANGES_REQUESTED": action = "requested changes on"; break;
                case "DISMISSED": continue;
            }
            if (mention) action = "mentioned you on";
            alerts.Add(new Notice { Url = link, Label = author + " " + (action == "commented" ? "commented on" : action)
                + " " + repo.Substring(6) + " #" + number });
        }
    }
    private bool MentionsMe(Dictionary<string,object> row)
    {
        if (mentionsFrom == DateTime.MaxValue || String.IsNullOrEmpty(login)) return false;
        string body = Regex.Replace(Text(row,"body"), @"```[\s\S]*?```|`[^`\n]*`|(?m:^>[^\n]*)", " ");
        return Regex.IsMatch(body, @"(?<![\w/@\\])@" + Regex.Escape(login) + @"(?![\w/-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
