using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using System.Threading;
using System.Web.Script.Serialization;

sealed class Artifact
{
    public string Source { get; set; }
    public string Hash { get; set; }
    public long ExpandedLimit { get; set; }
    public string TopLevelPrefix { get; set; }
    [ScriptIgnore] public string LocalPath { get; set; }
}

sealed class RepoOverlay
{
    public string Id { get; set; }
    public string ArchivePrefix { get; set; }
    public string SourceSubpath { get; set; }
    public string DestinationTarget { get; set; } // "GAMMA/mods" or "Anomaly" or "ProfileMod:<folder>"
    public bool DirectoriesOnly { get; set; }
    public Artifact Archive { get; set; }
}

sealed class Plan
{
    public string Revision { get; set; }
    public string MakerHash { get; set; }
    public string ProfileHash { get; set; }
    public string DefaultHash { get; set; }
    public Artifact Anomaly { get; set; }
    public Artifact Organizer { get; set; }
    public Artifact Gamma { get; set; }
    public List<RepoOverlay> AdditionalRepos { get; set; } = new List<RepoOverlay>();
    public Dictionary<string, Artifact> Mods = new Dictionary<string, Artifact>();
}

sealed class Receipt
{
    public int Schema = 1;
    public Plan Plan;
    public string Destination;
    public Dictionary<string, string> Inventory = new Dictionary<string, string>();
}

static class Profile
{
    public static string GamePath(string path)
    {
        // Qt byte array with UTF-8 bytes. Escape every byte to avoid greedy hex escapes.
        return "@ByteArray(" + String.Concat(Encoding.UTF8.GetBytes(path.Replace('\\', '/')).Select(b => "\\x" + b.ToString("x2"))) + ")";
    }

    public static void Write(string gamma, string game, string order)
    {
        string dir = Path.Combine(gamma, "profiles", "G.A.M.M.A");
        Directory.CreateDirectory(dir);
        foreach (string name in Catalog.Profile(order))
        {
            var folder = Guard.Child(gamma, "mods/" + name);
            if (name.EndsWith("_separator")) Directory.CreateDirectory(folder);
            Guard.Require(Directory.Exists(folder), "No verified mapping for profile entry " + name);
        }
        File.WriteAllText(Path.Combine(dir, "modlist.txt"), order);
        File.WriteAllText(Path.Combine(dir, "settings.txt"), "[General]\r\nLocalSaves=false\r\nLocalSettings=true\r\nAutomaticArchiveInvalidation=false\r\n");
        File.WriteAllText(Path.Combine(gamma, "portable.txt"), "");
        string bin = game.Replace('\\', '/') + "/bin";
        Guard.Require(bin.IndexOfAny(new[] { '"', '\r', '\n' }) < 0, "Unsupported executable path.");
        File.WriteAllLines(Path.Combine(gamma, "ModOrganizer.ini"), new[]{
            "[General]","gameName=STALKER Anomaly","gamePath="+GamePath(game),
            "selected_profile=@ByteArray(G.A.M.M.A)","first_start=false","version="+Catalog.Mo2Version,
            "[customExecutables]","size=1",@"1\title=Anomaly (DX11)",
            "1\\binary=\""+bin+"/AnomalyDX11.exe\"","1\\workingDirectory=\""+bin+"\"",
            @"1\arguments=",@"1\hide=false","[Settings]","MainWindow_executablesListBox_index=0"
        });
    }
}

sealed class InstallJob
{
    readonly SevenZip archives;
    readonly CancellationToken token;
    readonly Action<string> report;
    public InstallJob(SevenZip archives, CancellationToken token, Action<string> progress)
    {
        this.archives = archives; this.token = token; report = progress;
    }

    void Copy(string from, string to, bool overlay)
    {
        Guard.Require(Directory.Exists(from), "Missing input " + from);
        foreach (string file in SevenZip.Files(from))
        {
            token.ThrowIfCancellationRequested();
            var target = Guard.Child(to, file.Substring(from.Length + 1));
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(file, target, overlay);
        }
    }

    void AddMod(string input, string mods, Mod mod)
    {
        string folder = Guard.Child(mods, mod.Folder);
        Guard.Require(!Directory.Exists(folder), "Duplicate mod " + mod.Folder);
        foreach (var selection in mod.Selections)
        {
            string source = selection == "0" ? input : Guard.Child(input, selection);
            if (!Directory.Exists(Path.Combine(source, "gamedata")))
            {
                Guard.Require(selection != "0", "Unknown mod root for " + mod.Folder);
                Copy(source, Path.Combine(folder, "gamedata"), true);
            }
            else foreach (string part in new[] { "gamedata", "db", "appdata", "fomod" })
                {
                    var child = Path.Combine(source, part);
                    if (Directory.Exists(child)) Copy(child, Path.Combine(folder, part), true);
                }
        }
        Guard.Require(Directory.Exists(folder) && SevenZip.Files(folder).Any(), "Empty mod " + mod.Folder);
        foreach (var file in SevenZip.Files(folder))
            Guard.Require(!new[] { ".exe", ".dll", ".cmd", ".bat", ".ps1", ".lnk", ".com", ".scr", ".msi", ".vbs", ".js" }.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase), "Executable content needs review: " + mod.Folder);
        File.WriteAllLines(Path.Combine(folder, "meta.ini"), new[] { "[General]", "url=" + new Uri(mod.Source).AbsoluteUri, "repository=Other" });
    }

    void Expand(Artifact item, string dest)
    {
        token.ThrowIfCancellationRequested();
        report("Verifying and extracting " + item.Source);
        var opts = new ArchiveOptions
        {
            ExpandedBudget = item.ExpandedLimit,
            StripSingleTopLevel = !String.IsNullOrEmpty(item.TopLevelPrefix),
            ExpectedTopLevel = item.TopLevelPrefix
        };
        archives.Extract(item.LocalPath, item.Hash, dest, opts, token);
    }

    static string ResolvePackRoot(string upstreamDir)
    {
        string direct = Path.Combine(upstreamDir, "G.A.M.M.A");
        if (Directory.Exists(direct)) return direct;
        // Handle GitHub commit archive wrapper (e.g. Stalker_GAMMA-<sha>/G.A.M.M.A).
        var entries = Directory.EnumerateFileSystemEntries(upstreamDir).ToArray();
        if (entries.Length == 1 && Directory.Exists(entries[0]))
        {
            string nested = Path.Combine(entries[0], "G.A.M.M.A");
            if (Directory.Exists(nested)) return nested;
        }
        throw new InvalidDataException("Missing G.A.M.M.A folder in upstream archive.");
    }

    // Only trusted, fully resolved plans are constructed in code. Never deserialize a downloaded plan for execution.
    public Receipt Fresh(string destination, Plan plan)
    {
        return Fresh(destination, plan, null);
    }

    public Receipt Fresh(string destination, Plan plan, string journalPath)
    {
        destination = Path.GetFullPath(destination);
        Guard.Require(!Directory.Exists(destination) && !File.Exists(destination), "Choose a new installation directory. Existing data is preserved.");
        var parent = Directory.GetParent(destination);
        Guard.Require(parent != null && parent.Exists, "Choose an existing parent.");
        for (var dir = parent; dir != null; dir = dir.Parent) Guard.Plain(dir.FullName);
        var work = Path.Combine(parent.FullName, ".gs-" + Guid.NewGuid().ToString("N"));
        var staged = Path.Combine(work, "install");
        var game = Path.Combine(staged, "Anomaly");
        var gamma = Path.Combine(staged, "GAMMA");
        InstallJournal journal = null;
        if (!String.IsNullOrEmpty(journalPath))
        {
            if (File.Exists(journalPath))
            {
                journal = InstallJournal.Load(journalPath);
                if (String.IsNullOrEmpty(journal.InstallRoot)) journal.InstallRoot = destination;
                if (String.IsNullOrEmpty(journal.Revision)) journal.Revision = plan.Revision;
            }
            else
            {
                journal = new InstallJournal { InstallRoot = destination, Revision = plan.Revision };
            }
        }

        using (var gate = new FileStream(destination + ".install.lock", FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
        {
            Directory.CreateDirectory(staged);
            try
            {
                if (journal != null)
                {
                    EnsureJournalItem(journal, "gamma", "Repo", "Stalker_GAMMA", plan.Gamma.Hash, JobItemState.Extracting);
                    EnsureJournalItem(journal, "anomaly", "Anomaly", "Anomaly", plan.Anomaly.Hash, JobItemState.Pending);
                    EnsureJournalItem(journal, "mo2", "MO2", "MO2", plan.Organizer.Hash, JobItemState.Pending);
                    journal.Save(journalPath);
                }

                Expand(plan.Gamma, Path.Combine(work, "upstream"));
                string pack = ResolvePackRoot(Path.Combine(work, "upstream"));
                var maker = Guard.Child(pack, Catalog.Maker);
                var order = Guard.Child(pack, Catalog.Order);
                var defaults = Guard.Child(pack, Catalog.Defaults);
                Guard.Require(Guard.Digest(maker, token) == plan.MakerHash && Guard.Digest(order, token) == plan.ProfileHash &&
                    Guard.Digest(defaults, token) == plan.DefaultHash, "Mixed revision or altered upstream files.");
                var mods = Catalog.Parse(File.ReadAllText(maker));
                Guard.Require(plan.Mods.Count == mods.Count && mods.All(m => plan.Mods.ContainsKey(m.Number.ToString()) && plan.Mods[m.Number.ToString()].Source == m.Source),
                    "Incomplete archive identities for " + plan.Revision);

                if (journal != null)
                {
                    journal.SetState("gamma", JobItemState.Staged);
                    journal.SetState("anomaly", JobItemState.Extracting);
                    foreach (var m in mods)
                        EnsureJournalItem(journal, "mod-" + m.Number, "Mod", m.Folder, plan.Mods[m.Number.ToString()].Hash, JobItemState.Pending, m.Source);
                    journal.Save(journalPath);
                }

                Expand(plan.Anomaly, game);
                if (journal != null) { journal.SetState("anomaly", JobItemState.Staged); journal.SetState("mo2", JobItemState.Extracting); journal.Save(journalPath); }
                Expand(plan.Organizer, gamma);
                if (journal != null) { journal.SetState("mo2", JobItemState.Staged); journal.Save(journalPath); }

                string modRoot = Path.Combine(gamma, "mods");
                Directory.CreateDirectory(modRoot);

                // Deduplicate identical archive extractions while retaining each logical mod's independent instructions!
                var extractedByHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var mod in mods)
                {
                    var art = plan.Mods[mod.Number.ToString()];
                    string sharedExtract;
                    if (!extractedByHash.TryGetValue(art.Hash, out sharedExtract))
                    {
                        sharedExtract = Path.Combine(work, "arc-" + art.Hash.Substring(0, 16));
                        if (journal != null) { journal.SetState("mod-" + mod.Number, JobItemState.Extracting); journal.Save(journalPath); }
                        Expand(art, sharedExtract);
                        extractedByHash.Add(art.Hash, sharedExtract);
                    }
                    AddMod(sharedExtract, modRoot, mod);
                    if (journal != null) { journal.SetState("mod-" + mod.Number, JobItemState.Staged); journal.Save(journalPath); }
                }

                // Overlay base Stalker_GAMMA addons and patches.
                Copy(Path.Combine(pack, "modpack_addons"), modRoot, true);
                Copy(Path.Combine(pack, "modpack_patches"), game, true);

                // Apply any additional validated special repository overlays in explicit order.
                if (plan.AdditionalRepos != null)
                {
                    foreach (var extra in plan.AdditionalRepos)
                    {
                        string extraDir = Path.Combine(work, "repo-" + extra.Id);
                        Expand(extra.Archive, extraDir);
                        var spec = new SpecialRepoSpec
                        {
                            Id = extra.Id,
                            ArchivePrefix = extra.ArchivePrefix,
                            SourceSubpath = extra.SourceSubpath
                        };
                        string contentRoot = SpecialRepos.ResolveRepoContentRoot(extraDir, spec);
                        if (String.Equals(extra.DestinationTarget, "GAMMA/mods", StringComparison.OrdinalIgnoreCase))
                            SpecialRepos.OverlayDirectory(contentRoot, modRoot, true, extra.DirectoriesOnly, token);
                        else if (String.Equals(extra.DestinationTarget, "Anomaly", StringComparison.OrdinalIgnoreCase))
                            SpecialRepos.OverlayDirectory(contentRoot, game, true, extra.DirectoriesOnly, token);
                        else if (extra.DestinationTarget != null && extra.DestinationTarget.StartsWith("ProfileMod:", StringComparison.OrdinalIgnoreCase))
                        {
                            string modName = extra.DestinationTarget.Substring("ProfileMod:".Length);
                            string targetModDir = Guard.Child(modRoot, modName);
                            SpecialRepos.OverlayDirectory(contentRoot, Path.Combine(targetModDir, "gamedata"), true, extra.DirectoriesOnly, token);
                        }
                        else
                            throw new InvalidDataException("Unsupported overlay destination target: " + extra.DestinationTarget);
                    }
                }

                Guard.Require(File.Exists(Path.Combine(game, "AnomalyLauncher.exe")) &&
                    File.Exists(Path.Combine(game, "bin", "AnomalyDX11.exe")) && File.Exists(Path.Combine(gamma, "ModOrganizer.exe")) &&
                    Guard.Digest(Path.Combine(game, "appdata", "user.ltx"), token) == plan.DefaultHash, "Missing engine, MO2 or patched settings.");
                Profile.Write(gamma, Path.Combine(destination, "Anomaly"), File.ReadAllText(order));
                report("Recording installed files");
                var receipt = new Receipt { Destination = destination, Plan = plan };
                foreach (var file in SevenZip.Files(staged))
                {
                    var key = file.Substring(staged.Length + 1).Replace('\\', '/');
                    if (!UserOwned(key)) receipt.Inventory.Add(key, Guard.Digest(file, token));
                }
                File.WriteAllText(Path.Combine(staged, "install.json"), Json().Serialize(receipt));
                token.ThrowIfCancellationRequested();
                Directory.Move(staged, destination);
                if (journal != null)
                {
                    foreach (var item in journal.Items) item.State = JobItemState.Applied;
                    journal.Completed = true;
                    journal.Save(journalPath);
                }
                return receipt;
            }
            catch (OperationCanceledException)
            {
                if (journal != null) { journal.Save(journalPath); }
                throw;
            }
            finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
        }
    }

    static void EnsureJournalItem(InstallJournal journal, string id, string kind, string label, string sha, JobItemState state, string sourceUrl = null)
    {
        var existing = journal.Items.FirstOrDefault(i => String.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.State = state;
            existing.UpdatedUtc = DateTime.UtcNow.ToString("o");
            return;
        }
        journal.Items.Add(new JobItemRecord { Id = id, Kind = kind, Label = label, SourceUrl = sourceUrl, ExpectedSha256 = sha, State = state });
    }

    static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength=64000000 }; }
    static bool UserOwned(string key)
    {
        return new[] { "Anomaly/appdata/", "GAMMA/profiles/", "GAMMA/ModOrganizer.ini", "GAMMA/overwrite/" }
            .Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    public static Receipt LoadReceipt(string root)
    {
        Guard.Plain(root);
        var path = Path.Combine(root, "install.json");
        Guard.Plain(path);
        var receipt = Json().Deserialize<Receipt>(File.ReadAllText(path));
        Guard.Require(receipt != null && receipt.Schema == 1 && receipt.Inventory.Count > 0 && receipt.Destination == Path.GetFullPath(root), "Unknown installation state.");
        return receipt;
    }

    public static IntegrityReport VerifyDetailed(string root, CancellationToken token)
    {
        var receipt = LoadReceipt(root);
        return RepairService.InspectPatchAware(root, receipt, token);
    }

    public static IEnumerable<string> Verify(string root, CancellationToken token)
    {
        var receipt = LoadReceipt(root);
        foreach (var item in receipt.Inventory)
        {
            token.ThrowIfCancellationRequested();
            var file = Guard.Child(root, item.Key);
            for (var d = Directory.GetParent(file); d != null && d.FullName != root; d = d.Parent)
                if (d.Exists) Guard.Plain(d.FullName);
            if (!File.Exists(file)) yield return "Missing: " + item.Key;
            else if (Guard.Digest(file, token) != item.Value) yield return "Changed: " + item.Key;
        }
    }
}
