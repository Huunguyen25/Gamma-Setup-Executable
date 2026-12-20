using System;
using System.Linq;
using System.IO;

class Tests
{
    static void Assert(bool ok)
    {
        if (!ok)
            throw new Exception("Check failed");
    }
    static void Main(string[] args)
    {
        var s = new Sources();
        string md = File.ReadAllText("guide-fixture.md");
        s.Update(md.Replace("Y8NnGS", "changed"));
        Assert(s.pages[2].EndsWith("/changed"));
        s.Update(md.Replace("gofile.io", "gofile.io.invalid"));
        Assert(s.pages[2].EndsWith("/changed"));
        try
        {
            s.Update(md.Replace("2ceda178", "00000000"));
            throw new Exception("Accepted wrong hash");
        }
        catch (InvalidDataException)
        {
        }
        Assert(Sources.ModLink("<a href='/downloads/start/42'>", s.pages[0]).EndsWith("/42"));
        Assert(Sources.ModLink("<a href='/downloads/mirror/4?a=1&amp;b=2'>", s.pages[0]).EndsWith("&b=2"));
        Assert(Sources.ModLink("<a href='https://evilmoddb.com/downloads/mirror/4'>", s.pages[0]) == null);
        Assert(Sources.MediaKey("{\"response\":{\"folder_content\":{\"files\":[{\"filename\":\"GAMMA " +
                                "RC3.7z\",\"quickkey\":\"abc\"}]}}}") == "abc");
        Assert(Sources.Digest(new MemoryStream(new byte[0]), x =>
                                                             {}) ==
               "E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855");
        Console.WriteLine("Guide, link and hash tests passed");
        if (args.Length > 0)
        {
            string dest = Path.GetFullPath("trial-" + Guid.NewGuid());
            string archive = Path.GetFullPath("tiny.7z");
            try
            {
                Wizard.Extract(args[0], archive, dest, "missing", () => false,
                               (a, b, c) =>
                               {});
                throw new Exception("Missing marker accepted");
            }
            catch (IOException)
            {
                Assert(!Directory.Exists(dest));
            }
            Wizard.Extract(args[0], archive, dest, "sample.txt", () => false,
                           (a, b, c) =>
                           {});
            Assert(File.ReadAllText(Path.Combine(dest, "sample.txt")).Trim() == "sample");
            Directory.Delete(dest, true);
            Console.WriteLine("Extraction and rollback passed");
        }
    }
}
