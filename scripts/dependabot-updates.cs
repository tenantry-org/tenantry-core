// Says what .github/workflows/dependabot-merge.yml should do next about Dependabot's pull requests. It changes nothing.
// Usage:
//
//   dotnet run scripts/dependabot-updates.cs -- [--retry] [--watch <workflow file> ...] "<check>" ["<check>" ...]
//   dotnet run scripts/dependabot-updates.cs -- --explain <base> <head>
//
// The first reads the open pull requests with gh (GH_TOKEN, GITHUB_REPOSITORY) and their commits with git, from the
// origin remote. The checks are the names of those a pull request must pass; any other check on it must not fail
// either. It writes these to GITHUB_OUTPUT, and to the console:
//
//   action    merge, update (bring the branch up to date with master) or none; one pull request at a time, since each
//             merge leaves the others behind master, and their checks must run again on what master then holds
//   number, sha, base   the pull request, the commit of its branch that was looked at, and master's
//   settled   true when nothing is left to wait for, so findings is the whole list
//   findings  a list of what needs a person
//
// With --retry, a pull request whose checks failed is brought up to date when it is behind master, which may have the
// fix. The workflow passes it on its schedule only, so a push to master does not rerun every failed pull request.
//
// With --watch, a workflow whose newest run on master failed needs a person too, when a bot started it, as a merge by
// the app does: GitHub tells whoever started a run that it failed, and a bot reads no mail.
//
// The second says whether the difference between two commits is one the workflow may merge, and why not.
//
// A pull request is merged only when all it changes is versions, and each is a minor or patch update:
//
// - of a package or a .NET tool, from one exact version to another. A minor of a 0.x version may break as a major does,
//   and a range or a property is set by hand (.github/dependabot.yml), so both wait for a person.
// - of a database image the tests pin, with the same form of tag.
// - of an action that build-test.yml uses, since its run on the pull request has then run the new version. An action
//   only other workflows use, such as those that publish, has not run before it is merged.
//
// Lock files may change with them: CI's locked restore fails unless they match the versions.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

const string Checked = ".github/workflows/build-test.yml";

// How long checks may take to finish, and Dependabot to resolve a conflict, before a person should look
var patience = TimeSpan.FromHours(12);

if (args is ["--explain", var from, var to])
{
    var problems = Problems(from, to);
    Console.WriteLine(problems.Count == 0 ? "May be merged once its checks pass." : string.Join('\n', problems));
    return problems.Count == 0 ? 0 : 1;
}

var retry = args.Contains("--retry");
var watched = args.Zip(args.Skip(1)).Where(pair => pair.First == "--watch").Select(pair => pair.Second).ToList();
var required = args.Where((arg, i) => arg is not ("--retry" or "--watch") && (i == 0 || args[i - 1] != "--watch"))
    .ToList();
if (required.Count == 0 || required.Any(name => name.StartsWith("--", StringComparison.Ordinal)))
{
    Console.Error.WriteLine(
        "Usage: dotnet run scripts/dependabot-updates.cs -- [--retry] [--watch <workflow file> ...] \"<check>\" ...");
    return 2;
}

var repository = Environment.GetEnvironmentVariable("GITHUB_REPOSITORY")
    ?? throw new InvalidOperationException("Set GITHUB_REPOSITORY to owner/name.");

Git("fetch", "--quiet", "--no-tags", "origin", "+refs/heads/master:refs/remotes/origin/master");
var master = Git("rev-parse", "refs/remotes/origin/master").Trim();
var findings = new List<string>();
var ready = new List<Update>();
var behind = new List<Update>();
var waiting = new List<int>();

foreach (var pull in Api($"repos/{repository}/pulls?state=open&base=master&sort=created&direction=asc&per_page=100")
    .EnumerateArray()
    .Where(pull => pull.GetProperty("user").GetProperty("login").GetString() == "dependabot[bot]"
        && pull.GetProperty("head").GetProperty("repo") is { ValueKind: JsonValueKind.Object } head
        && head.GetProperty("full_name").GetString() == repository))
{
    var number = pull.GetProperty("number").GetInt32();
    var sha = pull.GetProperty("head").GetProperty("sha").GetString()!;
    var update = new Update(number, sha);
    var local = $"refs/remotes/pull/{number}";
    Git("fetch", "--quiet", "--no-tags", "origin", $"+refs/pull/{number}/head:{local}");
    if (Git("rev-parse", local).Trim() != sha)
    {
        Wait("its branch has just changed");
        continue;
    }

    var problems = Problems(master, sha);
    if (problems.Count > 0)
    {
        Report(string.Join("; ", problems));
        continue;
    }

    if (Run("git", ["merge-tree", "--write-tree", "--name-only", master, sha]).ExitCode != 0)
    {
        // Dependabot rebases a branch that conflicts, unless anything but Dependabot has pushed to it
        if (Age(master) < patience)
        {
            Wait("it conflicts with master, which Dependabot should resolve");
        }
        else
        {
            Report("conflicts with master, and Dependabot has not resolved it. Comment `@dependabot recreate` on it");
        }

        continue;
    }

    var isBehind = Run("git", ["merge-base", "--is-ancestor", master, sha]).ExitCode != 0;
    var (unfinished, failed) = Checks(sha);
    if (unfinished.Count > 0)
    {
        if (Age(sha) < patience)
        {
            Wait($"waiting for {string.Join(", ", unfinished)}");
        }
        else
        {
            Report($"has checks that have not finished: {string.Join(", ", unfinished)}");
        }
    }
    else if (failed.Count > 0)
    {
        if (isBehind && retry)
        {
            behind.Add(update);
        }

        Report($"failed {string.Join(", ", failed)}");
    }
    else
    {
        (isBehind ? behind : ready).Add(update);
        Console.WriteLine($"#{number}: its checks pass{(isBehind ? ", but it is behind master" : "")}");
    }

    void Wait(string why)
    {
        waiting.Add(number);
        Console.WriteLine($"#{number}: {why}");
    }

    void Report(string why)
    {
        findings.Add($"- #{number} ({pull.GetProperty("title").GetString()}): {why}.");
        Console.WriteLine($"#{number}: {why}");
    }
}

findings.AddRange(FailedDependabotRuns());
var running = false;
foreach (var workflow in watched)
{
    var newest = Api($"repos/{repository}/actions/workflows/{workflow}/runs?branch=master&per_page=1")
        .GetProperty("workflow_runs").EnumerateArray().FirstOrDefault();
    if (newest.ValueKind == JsonValueKind.Undefined)
    {
        continue;
    }

    var name = newest.GetProperty("name").GetString();
    if (newest.GetProperty("status").GetString() != "completed")
    {
        running = true;
        Console.WriteLine($"{name} is still running on master");
    }
    else if (newest.GetProperty("conclusion").GetString() is not ("success" or "cancelled" or "skipped")
        && newest.GetProperty("actor").GetProperty("type").GetString() == "Bot")
    {
        findings.Add($"- {name} failed on master: {newest.GetProperty("html_url").GetString()}");
    }
}

// Only one branch is brought up to date at a time, and none while another's checks run, as a merge would undo it
var (action, chosen) = ready.Count > 0 ? ("merge", ready[0])
    : behind.Count > 0 && waiting.Count == 0 ? ("update", behind[0])
    : ("none", null);
var settled = action == "none" && waiting.Count == 0 && !running;

Console.WriteLine(chosen is null ? "Next: nothing" : $"Next: {action} #{chosen.Number} at {chosen.Sha}");
Console.WriteLine(findings.Count == 0 ? "Nothing needs a person." : "Needs a person:\n" + string.Join('\n', findings));
if (Environment.GetEnvironmentVariable("GITHUB_OUTPUT") is { Length: > 0 } output)
{
    var delimiter = $"findings-{Guid.NewGuid()}";
    File.AppendAllText(output, $"""
        action={action}
        number={chosen?.Number.ToString(CultureInfo.InvariantCulture)}
        sha={chosen?.Sha}
        base={master}
        settled={(settled ? "true" : "false")}
        findings<<{delimiter}
        {string.Join('\n', findings)}
        {delimiter}

        """);
}

return 0;

// The checks on a commit that have not finished (a required one that has not started among them), and those that
// failed. A check that ran more than once counts by its last run.
(List<string> Unfinished, List<string> Failed) Checks(string sha)
{
    var runs = new List<(string Name, string App, long Id, string? Conclusion)>();
    for (var page = 1; ; page++)
    {
        var batch = Api($"repos/{repository}/commits/{sha}/check-runs?per_page=100&page={page}").GetProperty("check_runs");
        runs.AddRange(batch.EnumerateArray().Select(run => (
            run.GetProperty("name").GetString()!,
            run.GetProperty("app").GetProperty("slug").GetString()!,
            run.GetProperty("id").GetInt64(),
            run.GetProperty("status").GetString() == "completed" ? run.GetProperty("conclusion").GetString() : null)));
        if (batch.GetArrayLength() < 100)
        {
            break;
        }
    }

    var latest = runs.GroupBy(run => (run.Name, run.App)).Select(group => group.MaxBy(run => run.Id)).ToList();
    var unfinished = latest.Where(run => run.Conclusion is null).Select(run => run.Name).ToList();
    var failed = latest.Where(run => run.Conclusion is not (null or "success" or "skipped" or "neutral"))
        .Select(run => run.Name).ToList();
    foreach (var name in required)
    {
        var run = latest.FirstOrDefault(run => run.Name == name && run.App == "github-actions");
        if (run.Name is null)
        {
            unfinished.Add(name);
        }
        else if (run.Conclusion is "skipped" or "neutral")
        {
            failed.Add($"{name} ({run.Conclusion})");
        }
    }

    return (unfinished, failed);
}

// Dependabot's own runs: one entry for each ecosystem and folder whose newest run failed, as no pull request comes then
IEnumerable<string> FailedDependabotRuns() =>
    Api($"repos/{repository}/actions/runs?event=dynamic&status=completed&per_page=100").GetProperty("workflow_runs")
        .EnumerateArray()
        .Where(run => run.GetProperty("path").GetString() == "dynamic/dependabot/dependabot-updates")
        // "nuget in /. - Update #123" for a scheduled run, "nuget in / for xunit.v3 - Update #124" for a pull request's
        .GroupBy(run => Regex.Replace(run.GetProperty("name").GetString()!, @"/?\.?( for .*)? - Update #\d+$", ""))
        .Select(group => (Name: group.Key, Newest: group.MaxBy(run => run.GetProperty("id").GetInt64())))
        .Where(entry => entry.Newest.GetProperty("conclusion").GetString() is not ("success" or "cancelled" or "skipped"))
        .Select(entry => $"- Dependabot's last run for {entry.Name} failed: {entry.Newest.GetProperty("html_url").GetString()}")
        .Order(StringComparer.Ordinal);

// Why the changes on head since it left base are not ones to merge without a person; none when they are
static List<string> Problems(string from, string to)
{
    var problems = new List<string>();
    var versions = 0;
    var path = "";
    var lines = Git("diff", "--unified=0", "--no-renames", "--no-color", "--no-ext-diff", $"{from}...{to}").Split('\n');
    for (var i = 0; i < lines.Length; i++)
    {
        var line = lines[i];
        if (line.StartsWith("diff --git a/", StringComparison.Ordinal))
        {
            // "diff --git a/<path> b/<path>", the same path twice without renames
            path = line["diff --git a/".Length..][..((line.Length - "diff --git a/ b/".Length) / 2)];
        }
        else if (Regex.Match(line, @"^@@ -\d+(?:,(\d+))? \+(\d+)(?:,(\d+))? @@") is { Success: true } hunk)
        {
            var removed = hunk.Groups[1].Success ? int.Parse(hunk.Groups[1].Value, CultureInfo.InvariantCulture) : 1;
            var added = hunk.Groups[3].Success ? int.Parse(hunk.Groups[3].Value, CultureInfo.InvariantCulture) : 1;
            var first = int.Parse(hunk.Groups[2].Value, CultureInfo.InvariantCulture);
            var content = lines[(i + 1)..].Where(text => !text.StartsWith('\\')).Take(removed + added)
                .Select(text => text[1..].TrimEnd('\r')).ToList();
            i += removed + added + lines[(i + 1)..].Take(removed + added + 2).Count(text => text.StartsWith('\\'));
            if (Path.GetFileName(path) == "packages.lock.json")
            {
                continue;
            }

            if (removed != added)
            {
                problems.Add($"changes more than versions in {path}");
                continue;
            }

            for (var j = 0; j < removed; j++)
            {
                versions++;
                if (Problem(path, content[j], content[removed + j], first + j, to) is { } problem)
                {
                    problems.Add(problem);
                }
            }
        }
        else if (line.Length > 0 && !Regex.IsMatch(line, @"^(index [0-9a-f]+\.\.[0-9a-f]+ 100(644|755)|--- a/.*|\+\+\+ b/.*)$"))
        {
            // A new, deleted or binary file, or a changed mode
            problems.Add($"changes more than versions in {path}");
        }
    }

    if (versions == 0 && problems.Count == 0)
    {
        problems.Add("changes no version it declares");
    }

    return problems.Distinct().ToList();
}

// Why one changed line is not a version to raise without a person; null when it is
static string? Problem(string path, string before, string after, int lineNumber, string commit)
{
    var other = $"changes more than versions in {path}";
    var file = Path.GetFileName(path);
    var pattern = path.StartsWith(".github/workflows/", StringComparison.Ordinal)
        ? @"^(?<rest>\s*(?:- )?uses: (?<name>[\w.-]+/[\w./-]+)@)(?<sha>[0-9a-f]{40}) # v(?<version>\S+)(?<end>)$"
        : file == "dotnet-tools.json" ? @"^(?<rest>\s*""version"": "")(?<version>[^""]+)(?<end>"",?)$"
        : Path.GetExtension(file) is ".props" or ".targets" or ".csproj"
            ? @"^(?<rest>\s*<Package(?:Version|Reference) (?:Include|Update)=""(?<name>[^""]+)"" Version(?:Override)?="")(?<version>[^""]+)(?<end>"".*)$"
        : file == "compose.yml" ? @"^(?<rest>\s*image: (?<name>[\w./-]+):)(?<version>[\w.-]+)(?<end>)$"
        : null;
    if (pattern is null)
    {
        return other;
    }

    var (old, @new) = (Regex.Match(before, pattern), Regex.Match(after, pattern));
    if (!old.Success || !@new.Success || old.Groups["rest"].Value != @new.Groups["rest"].Value
        || old.Groups["end"].Value != @new.Groups["end"].Value)
    {
        return other;
    }

    var name = file == "dotnet-tools.json" ? Tool(commit, path, lineNumber) : @new.Groups["name"].Value;
    var (was, now) = (old.Groups["version"].Value, @new.Groups["version"].Value);
    var change = $"{name} {was} → {now}";
    if (file == "compose.yml")
    {
        // The same form of tag: 16.15-alpine3.24 and 16.16-alpine3.24, 2022-CU27-ubuntu-22.04 and 2022-CU28-ubuntu-22.04
        return Form(was) != Form(now) || Numbers(was) is [] ? $"{change} has another form of tag"
            : Compare(Numbers(was), Numbers(now)) >= 0 ? $"{change} is not a newer version"
            : Numbers(was)[0] != Numbers(now)[0] ? $"{change} is a new major version"
            : null;
    }

    if (!Regex.IsMatch(was, @"^\d+(\.\d+){1,3}$") || !Regex.IsMatch(now, @"^\d+(\.\d+){1,3}$"))
    {
        return $"{change} is not from one exact stable version to another";
    }

    var (oldNumbers, newNumbers) = (Numbers(was), Numbers(now));
    if (Compare(oldNumbers, newNumbers) >= 0)
    {
        return $"{change} is not a newer version";
    }

    if (oldNumbers[0] != newNumbers[0])
    {
        return $"{change} is a new major version";
    }

    if (oldNumbers[0] == 0 && oldNumbers[1] != newNumbers[1])
    {
        return $"{change} is a new minor of a 0.x version, which may break as a major does";
    }

    if (@new.Groups["sha"].Success
        && !Git("show", $"{commit}:{Checked}").Contains($"uses: {name}@{@new.Groups["sha"].Value} ", StringComparison.Ordinal))
    {
        return $"{change} is an action the pull request's checks do not run";
    }

    return null;
}

static string Form(string tag) => Regex.Replace(tag, @"\d+", "0");

static List<long> Numbers(string version) =>
    Regex.Matches(version, @"\d+").Select(match => long.Parse(match.Value, CultureInfo.InvariantCulture)).ToList();

static int Compare(List<long> left, List<long> right)
{
    for (var i = 0; i < Math.Max(left.Count, right.Count); i++)
    {
        var order = left.ElementAtOrDefault(i).CompareTo(right.ElementAtOrDefault(i));
        if (order != 0)
        {
            return order;
        }
    }

    return 0;
}

// The tool whose version is on this line of dotnet-tools.json: the nearest name above it
static string Tool(string commit, string path, int lineNumber) =>
    Git("show", $"{commit}:{path}").Split('\n').Take(lineNumber)
        .Select(line => Regex.Match(line, @"^\s*""([^""]+)"": \{")).Last(match => match.Success).Groups[1].Value;

static TimeSpan Age(string commit) =>
    DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(
        long.Parse(Git("show", "--no-patch", "--format=%ct", commit).Trim(), CultureInfo.InvariantCulture));

// A GET request, tried three times: a failure here would open an issue
static JsonElement Api(string path)
{
    for (var attempt = 1; ; attempt++)
    {
        var (exitCode, output, error) = Run("gh", ["api", path]);
        if (exitCode == 0)
        {
            return JsonDocument.Parse(output).RootElement;
        }

        if (attempt == 3)
        {
            throw new InvalidOperationException($"gh api {path} failed: {error}");
        }

        Thread.Sleep(TimeSpan.FromSeconds(5 * attempt));
    }
}

static string Git(params string[] arguments)
{
    var (exitCode, output, error) = Run("git", arguments);
    return exitCode == 0
        ? output
        : throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed: {error}");
}

static (int ExitCode, string Output, string Error) Run(string command, string[] arguments)
{
    using var process = Process.Start(new ProcessStartInfo(command, arguments)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
    })!;
    var error = process.StandardError.ReadToEndAsync();
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return (process.ExitCode, output, error.Result);
}

internal sealed record Update(int Number, string Sha);
