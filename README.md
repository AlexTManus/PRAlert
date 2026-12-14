## PR Alert ##

```text
   o       o      PPPP   RRRR        A    L      EEEEE  RRRR   TTTTT
   |       |      P   P  R   R      A A   L      E      R   R    T
   |   <---'      PPPP   RRRR      AAAAA  L      EEEE   RRRR     T
   |              P      R  R      A   A  L      E      R  R     T
   o              P      R   R     A   A  LLLLL  EEEEE  R   R    T
```

A small Windows tray app that checks GitHub for open pull requests awaiting your personal review. Click an alert to open the PR.

**Run:** Install [GitHub CLI](https://cli.github.com/), sign in to GitHub.com with `gh auth login`, and launch `PR Alert.exe`. Requires .NET Framework 4.8 or later.

**GitHub connection:** PR Alert looks for GitHub CLI on PATH and in its usual Windows install directories. After installing GitHub CLI, exit and reopen PR Alert. In a new terminal under the same Windows account, run the following checks. Select the failed check status in the tray menu to see the CLI error.

~~~powershell
gh --version
gh auth status --hostname github.com
gh search prs --review-requested=@me --state=open --draft=false --limit 1000 --json url --jq '.[].url'
~~~

If authentication is missing, run `gh auth login --hostname github.com`, then select **Check now** in the tray menu. An empty result from the last command means there are no open review requests in your personal queue.

**Notifications:** PR Alert sends Windows toasts and registers a per-user Start menu shortcut for Notification Center. On Windows 11, press **Win+N** to revisit alerts. Clicking a notification opens its own link, even after PR Alert exits. Windows notification preferences control banners and history. If toast delivery fails, PR Alert falls back to a tray balloon.

**Configure:** Right-click the tray icon and choose **Settings**. Here you can set the polling interval (60 to 3,600 seconds, default 60). **Start with Windows** does exactly that. If you relocate the executable, open its Settings and save them again.

**Pull request alerts:** In Settings, enable **Feedback on PRs I own or have reviewed** for new conversation comments, inline comments, and submitted reviews from other people on open PRs. Monitoring starts when you enable it and follows your GitHub notifications inbox. Your CLI login needs inbox access and read access to the repositories. The **PR feedback** tray submenu shows recent links and any feedback-check error. GitHub's notification polling interval also applies.

Three other alerts are individually selectable in the same section:

- **Direct @mentions on pull requests** links to new PR descriptions, comments or reviews that mention your username, including PRs outside your review queue. It shares the feedback inbox check.
- **Required checks fail on my PRs** opens the failed check when its provider supplies a link.
- **My PR becomes ready to merge** opens a non-draft PR when GitHub reports it mergeable, its required checks have passed or been skipped, and its review requirements are satisfied.

CI and merge monitoring start with a quiet baseline. They share a paginated check of your open PRs and fetch required-check details when needed. Recent CI and merge alerts appear in **My PR alerts**.

**Build:** Run `Build.cmd` on 64-bit Windows. The executable embeds the icon and can be copied on its own.

**Test:** Run `Build.cmd test` to build the executable and run the offline regression suite. It covers CLI process handling, saved settings, pull request and feedback alerts, pagination, and toast payloads.

Enjoy.
