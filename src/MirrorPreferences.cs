using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

// Public GAMMA information is advisory only. It may rank links already
// offered by ModDB; it cannot invent a URL, bypass a restriction or authorize a transfer.
sealed class MirrorPreferences
{
    public const string AvailabilityUrl="https://stalker-gamma.com/api/mirrors";
    public const string FallbackUrl="https://raw.githubusercontent.com/Grokitach/Stalker_GAMMA/main/moddb_mirrors.txt";
    readonly Func<string,CancellationToken,Task<string>> fetch;
    Dictionary<string,double> priorities;
    public MirrorPreferences(Func<string,CancellationToken,Task<string>> fetch) {this.fetch=fetch;}

    internal static Dictionary<string,double> ParseAvailability(string text)
    {
        var result=new Dictionary<string,double>(StringComparer.Ordinal);
        // Older launcher format: tab-separated mirror ID in column 2,
        // numeric load in the penultimate whitespace-separated field.
        foreach(var line in (text??"").Split('\n'))
        {
            var fields=line.Trim().Split('\t');
            var words=line.Trim().Split((char[])null,StringSplitOptions.RemoveEmptyEntries);
            int id; double load;
            if(fields.Length<2 || words.Length<3 ||
                !Int32.TryParse(fields[1].Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out id) || id<=0 ||
                !Double.TryParse(words[words.Length-2],NumberStyles.Float,CultureInfo.InvariantCulture,out load) ||
                Double.IsNaN(load) || Double.IsInfinity(load) || load<0) continue;
            string key=id.ToString(CultureInfo.InvariantCulture);
            if(result.ContainsKey(key)) result[key]=Math.Max(result[key],load);
            else result.Add(key,load);
        }
        return result;
    }

    internal static Dictionary<string,double> ParseFallback(string text)
    {
        var result=new Dictionary<string,double>(StringComparer.Ordinal);
        foreach(var line in (text??"").Split('\n'))
        {
            int id;
            if(Int32.TryParse(line.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out id) && id>0)
            {
                string key=id.ToString(CultureInfo.InvariantCulture);
                if(!result.ContainsKey(key)) result.Add(key,result.Count);
            }
        }
        return result;
    }

    async Task<string> OptionalFetch(string url,CancellationToken token)
    {
        using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try {return await fetch(url,timeout.Token).ConfigureAwait(false);}
            catch(Exception ex) when(ex is System.IO.IOException || ex is System.Net.Http.HttpRequestException ||
                ex is OperationCanceledException || ex is InvalidOperationException || ex is System.IO.InvalidDataException)
            {token.ThrowIfCancellationRequested();return null;}
        }
    }

    // Caller serializes ModDB work, so one in-memory lookup per installation is sufficient.
    public async Task<List<string>> RankAsync(List<string> advertised,CancellationToken token)
    {
        if(advertised.Count<2) return advertised;
        if(priorities==null)
        {
            priorities=ParseAvailability(await OptionalFetch(AvailabilityUrl,token).ConfigureAwait(false));
            if(priorities.Count==0) priorities=ParseFallback(await OptionalFetch(FallbackUrl,token).ConfigureAwait(false));
        }
        return advertised.OrderBy(url=>{
            var parts=new Uri(url).AbsolutePath.Split('/');
            double rank;
            return parts.Length>4 && priorities.TryGetValue(parts[4],out rank)?rank:Double.PositiveInfinity;
        }).ToList();
    }
}
