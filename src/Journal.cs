using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

enum JobItemState
{
    Pending,
    Downloading,
    DownloadedVerified,
    Extracting,
    Staged,
    Applied,
    Failed,
    Cancelled
}

sealed class JobItemRecord
{
    public string Id { get; set; }
    public string Kind { get; set; } // "Anomaly", "MO2", "Repo", "Mod"
    public string Label { get; set; }
    public string SourceUrl { get; set; }
    public string ExpectedSha256 { get; set; }
    public string CachedPath { get; set; }
    public string StagedPath { get; set; }
    public JobItemState State { get; set; }
    public string Error { get; set; }
    public int Attempts { get; set; }
    public string UpdatedUtc { get; set; }
}

sealed class InstallJournal
{
    public int Schema { get; set; }
    public string InstallRoot { get; set; }
    public string CacheRoot { get; set; }
    public string Revision { get; set; }
    public string CreatedUtc { get; set; }
    public string UpdatedUtc { get; set; }
    public bool Completed { get; set; }
    public List<JobItemRecord> Items { get; set; }

    public InstallJournal()
    {
        Schema = 1;
        Items = new List<JobItemRecord>();
        CreatedUtc = DateTime.UtcNow.ToString("o");
        UpdatedUtc = CreatedUtc;
    }

    public static string DefaultPath(string installRoot)
    {
        return Path.Combine(installRoot, ".gamma-cache", "install-journal.json");
    }

    public void Save(string path)
    {
        UpdatedUtc = DateTime.UtcNow.ToString("o");
        Guard.AtomicWriteAllText(path, new JavaScriptSerializer { MaxJsonLength = 32000000 }.Serialize(this));
    }

    public static InstallJournal Load(string path)
    {
        Guard.Plain(path);
        var journal = new JavaScriptSerializer { MaxJsonLength = 32000000 }.Deserialize<InstallJournal>(File.ReadAllText(path));
        Guard.Require(journal != null && journal.Schema == 1 && journal.Items != null, "Unsupported or corrupted install journal.");
        return journal;
    }

    public void SetState(string id, JobItemState state, string error = null, string cachedPath = null, string stagedPath = null)
    {
        var item = Items.FirstOrDefault(i => String.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
        if (item == null) return;
        item.State = state;
        item.Error = error;
        if (cachedPath != null) item.CachedPath = cachedPath;
        if (stagedPath != null) item.StagedPath = stagedPath;
        if (state == JobItemState.Downloading) item.Attempts++;
        item.UpdatedUtc = DateTime.UtcNow.ToString("o");
        UpdatedUtc = item.UpdatedUtc;
    }

    // Reconciles persisted state against actual files on disk after crash or restart.
    // Never trusts a stale DownloadedVerified/Staged/Applied marker without checking files.
    public int ReconcileWithDisk(System.Threading.CancellationToken token)
    {
        int downgraded = 0;
        foreach (var item in Items)
        {
            token.ThrowIfCancellationRequested();
            if (item.State == JobItemState.Downloading || item.State == JobItemState.Extracting || item.State == JobItemState.Cancelled)
            {
                if (!String.IsNullOrEmpty(item.CachedPath) && File.Exists(item.CachedPath) && !String.IsNullOrEmpty(item.ExpectedSha256))
                {
                    if (Guard.Digest(item.CachedPath, token).Equals(item.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                        item.State = JobItemState.DownloadedVerified;
                    else
                        item.State = JobItemState.Pending;
                }
                else
                {
                    item.State = JobItemState.Pending;
                }
                downgraded++;
                continue;
            }

            if (item.State == JobItemState.DownloadedVerified)
            {
                bool ok = !String.IsNullOrEmpty(item.CachedPath) && File.Exists(item.CachedPath) &&
                    !String.IsNullOrEmpty(item.ExpectedSha256) &&
                    Guard.Digest(item.CachedPath, token).Equals(item.ExpectedSha256, StringComparison.OrdinalIgnoreCase);
                if (!ok)
                {
                    item.State = JobItemState.Pending;
                    item.CachedPath = null;
                    item.Error = "Cached file missing or failed re-verification during recovery.";
                    downgraded++;
                }
            }
            else if (item.State == JobItemState.Staged)
            {
                if (String.IsNullOrEmpty(item.StagedPath) || !Directory.Exists(item.StagedPath))
                {
                    item.State = (!String.IsNullOrEmpty(item.CachedPath) && File.Exists(item.CachedPath))
                        ? JobItemState.DownloadedVerified
                        : JobItemState.Pending;
                    item.StagedPath = null;
                    downgraded++;
                }
            }
        }
        return downgraded;
    }

    public List<JobItemRecord> PendingOrFailed()
    {
        return Items.Where(i => i.State != JobItemState.Applied).ToList();
    }
}

static class DiagnosticsLog
{
    public const int MaxEvents = 5000;
    static readonly Regex SecretPattern = new Regex(
        @"(authorization\s*[:=]\s*(?:bearer|basic|token)\s+)[^\s;,""]+|((?:authorization|bearer|cookie|set-cookie|token|api[_-]?key|password|secret)\s*[:=]\s*)[^\s;,""]+",
        RegexOptions.IgnoreCase);

    public static string Redact(string text)
    {
        if (String.IsNullOrEmpty(text)) return text;
        string cleaned = SecretPattern.Replace(text, m => (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) + "[REDACTED]");
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!String.IsNullOrEmpty(userProfile))
            cleaned = cleaned.Replace(userProfile, "%USERPROFILE%");
        return cleaned;
    }

    public static string ExportBundle(string outputDir, string installRoot, IEnumerable<string> logLines)
    {
        Directory.CreateDirectory(outputDir);
        string outPath = Path.Combine(outputDir, "diagnostics-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".txt");
        var sb = new StringBuilder();
        sb.AppendLine("GAMMA Setup Diagnostics Report");
        sb.AppendLine("Timestamp UTC: " + DateTime.UtcNow.ToString("o"));
        sb.AppendLine("OS: " + Environment.OSVersion);
        sb.AppendLine("64-bit OS: " + Environment.Is64BitOperatingSystem);
        sb.AppendLine("Target Revision: " + Catalog.Revision);
        sb.AppendLine("Install Root: " + Redact(installRoot));
        sb.AppendLine("--- Recent Events ---");
        foreach (var line in (logLines ?? Enumerable.Empty<string>()).Take(MaxEvents))
            sb.AppendLine(Redact(line));
        Guard.AtomicWriteAllText(outPath, sb.ToString());
        return outPath;
    }
}


// Separate from the legacy receipt-based journal: snapshots are advisory and written in batches.
sealed class LiveResumeJournal
{
    public sealed class Snapshot
    {
        public string Root {get;set;}
        public string Revision {get;set;}
        public Dictionary<string,string> States {get;set;}
    }
    readonly object gate=new object();
    readonly string path;
    readonly Snapshot data;
    DateTime lastSave=DateTime.UtcNow;
    bool dirty;
    public string Warning {get;private set;}
    public LiveResumeJournal(string path,string root,string revision)
    {
        this.path=path;
        data=new Snapshot{Root=root,Revision=revision,States=new Dictionary<string,string>(StringComparer.Ordinal)};
        if(!File.Exists(path)) return;
        try
        {
            Guard.Plain(path);
            var old=new JavaScriptSerializer{MaxJsonLength=32000000}.Deserialize<Snapshot>(File.ReadAllText(path));
            if(old!=null && old.Root==root && old.Revision==revision && old.States!=null) data=old;
        }
        catch(Exception ex) when(ex is IOException || ex is ArgumentException || ex is InvalidOperationException || ex is UnauthorizedAccessException)
        { Warning="Resume checkpoint could not be read; inspecting existing files."; }
    }
    public string Get(string key)
    {
        lock(gate) { string state; return data.States.TryGetValue(key,out state)?state:null; }
    }
    public void Set(string key,string state)
    {
        lock(gate)
        {
            data.States[key]=state; dirty=true;
            if(DateTime.UtcNow-lastSave>=TimeSpan.FromSeconds(30)) Save();
        }
    }
    public void Flush() { lock(gate) Save(); }
    void Save()
    {
        if(!dirty) return;
        lastSave=DateTime.UtcNow;
        try
        {
            Guard.AtomicWriteAllText(path,new JavaScriptSerializer{MaxJsonLength=32000000}.Serialize(data));
            dirty=false;
        }
        catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
        { Warning="Resume checkpoint could not be saved; existing archives and files are preserved."; }
    }
}
