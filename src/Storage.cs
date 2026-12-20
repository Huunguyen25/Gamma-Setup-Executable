using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

sealed class VolumeEstimate
{
    public string VolumeRoot;
    public long AvailableBytes;
    public long RequiredFinalBytes;
    public long RequiredPeakBytes;
    public long ShortfallBytes { get { return Math.Max(0, RequiredPeakBytes - AvailableBytes); } }
    public bool HasSufficientSpace { get { return AvailableBytes >= RequiredPeakBytes; } }
}

sealed class StoragePreflightResult
{
    public string InstallRoot;
    public string AnomalyPath;
    public string GammaPath;
    public string CachePath;
    public CacheMode CacheMode;
    public List<VolumeEstimate> Volumes = new List<VolumeEstimate>();
    public List<string> Errors = new List<string>();
    public bool Passed { get { return Errors.Count == 0 && Volumes.All(v => v.HasSufficientSpace); } }
}

static class StoragePreflight
{
    // Conservative planning defaults until live manifest provides exact archive sizes.
    public const long EstimatedAnomalyDownloadBytes = 10L * 1024 * 1024 * 1024;
    public const long EstimatedAnomalyExpandedBytes = 18L * 1024 * 1024 * 1024;
    public const long EstimatedGammaModsDownloadBytes = 42L * 1024 * 1024 * 1024;
    public const long EstimatedGammaModsExpandedBytes = 82L * 1024 * 1024 * 1024;
    public const long EstimatedPeakStagingBufferBytes = 12L * 1024 * 1024 * 1024;

    public static StoragePreflightResult Evaluate(
        string installRoot,
        string cacheRoot,
        CacheMode mode,
        long anomalyDownloadBytes,
        long anomalyExpandedBytes,
        long gammaDownloadBytes,
        long gammaExpandedBytes,
        long peakStagingBytes)
    {
        var result = new StoragePreflightResult
        {
            InstallRoot = Path.GetFullPath(installRoot),
            AnomalyPath = Path.Combine(Path.GetFullPath(installRoot), "Anomaly"),
            GammaPath = Path.Combine(Path.GetFullPath(installRoot), "GAMMA"),
            CachePath = Path.GetFullPath(cacheRoot),
            CacheMode = mode
        };

        if (Guard.PathsOverlap(result.AnomalyPath, result.CachePath))
            result.Errors.Add("Cache folder cannot overlap with Anomaly folder.");
        if (Guard.PathsOverlap(result.GammaPath, result.CachePath))
            result.Errors.Add("Cache folder cannot overlap with GAMMA folder.");
        if (Guard.IsInside(result.InstallRoot, result.CachePath))
            result.Errors.Add("Install folder cannot be placed inside cache folder.");

        var byVolume = new Dictionary<string, VolumeEstimate>(StringComparer.OrdinalIgnoreCase);
        Func<string, VolumeEstimate> bucket = path =>
        {
            string vol = Path.GetPathRoot(Path.GetFullPath(path));
            VolumeEstimate est;
            if (!byVolume.TryGetValue(vol, out est))
            {
                long avail = 0;
                try
                {
                    var di = new DriveInfo(vol);
                    if (!di.IsReady) result.Errors.Add("Drive " + vol + " is not ready.");
                    else avail = di.AvailableFreeSpace;
                }
                catch (Exception ex) { result.Errors.Add("Cannot inspect drive " + vol + ": " + ex.Message); }
                est = new VolumeEstimate { VolumeRoot = vol, AvailableBytes = avail };
                byVolume.Add(vol, est);
            }
            return est;
        };

        long totalInstallFinal = anomalyExpandedBytes + gammaExpandedBytes;
        long totalDownload = anomalyDownloadBytes + gammaDownloadBytes;

        var installVol = bucket(result.InstallRoot);
        installVol.RequiredFinalBytes += totalInstallFinal;
        installVol.RequiredPeakBytes += totalInstallFinal + peakStagingBytes;

        var cacheVol = bucket(result.CachePath);
        if (mode == CacheMode.Standard)
            cacheVol.RequiredFinalBytes += totalDownload;
        cacheVol.RequiredPeakBytes += totalDownload;

        result.Volumes.AddRange(byVolume.Values.OrderBy(v => v.VolumeRoot, StringComparer.OrdinalIgnoreCase));
        foreach (var v in result.Volumes.Where(x => !x.HasSufficientSpace))
            result.Errors.Add("Insufficient space on " + v.VolumeRoot + ": need " + FormatBytes(v.RequiredPeakBytes) +
                " peak, have " + FormatBytes(v.AvailableBytes) + " (short by " + FormatBytes(v.ShortfallBytes) + ").");

        return result;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024 * 1024)).ToString("0.0") + " GB";
        if (bytes >= 1024L * 1024) return (bytes / (1024.0 * 1024)).ToString("0.0") + " MB";
        if (bytes >= 1024L) return (bytes / 1024.0).ToString("0.0") + " KB";
        return bytes + " B";
    }
}
