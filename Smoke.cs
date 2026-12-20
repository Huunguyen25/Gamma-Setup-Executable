using System;
using System.Windows.Forms;
using System.Linq;
using System.IO;
using System.Diagnostics;
using System.Threading;

static class Smoke
{
    static Panel Body(SetupView view) => view.Controls.OfType<Panel>().Single();
    static TextBox PathBox(SetupView view) => Body(view).Controls.OfType<Panel>().SelectMany(p=>p.Controls.OfType<TextBox>()).Single();
    static Button GetButton(SetupView view,string name) => view.Controls.OfType<Button>().Single(b=>b.Text.StartsWith(name));
    static SetupView Active(SetupWindow window) => window.Controls.OfType<SetupView>().Single(v=>v.Visible);
    static void Check(bool value,string error) { if(!value) throw new Exception(error); }
    static void Preview(SetupView view,string expected)
    {
        Check(Body(view).Controls.OfType<Label>().Any(l=>l.Text.Contains(expected) && l.Text.Contains(".gamma-cache")),"Incorrect install/cache preview: "+expected);
    }
    static void Wait(Func<bool> predicate)
    {
        var timer=Stopwatch.StartNew();
        while(!predicate() && timer.ElapsedMilliseconds<5000)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }
        Check(predicate(),"Background location check timed out.");
    }
    public static void CheckWindow()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using(var window=new SetupWindow(false))
        {
            window.Show();
            var standard=Active(window);
            Check(standard is Standard.Wizard,"Standard is not the default.");
            var textbox=PathBox(standard);
            var selected=Path.Combine(Path.GetPathRoot(Environment.SystemDirectory),"GammaSmoke-"+Guid.NewGuid().ToString("N"));
            var expected=Path.Combine(selected,"STALKER");
            textbox.Text=selected;
            Preview(standard,expected);
            Check(Install.PreviewLocation(@"D:\Games")==@"D:\Games\STALKER","Alternate drive preview failed.");
            Check(Install.PreviewLocation(@"D:\Games\STALKER\")==@"D:\Games\STALKER","STALKER was appended twice.");
            Check(Install.ResolveLocation(selected)==expected,"Actual root differs from the preview.");
            var standardPathBounds=PathBox(standard).Parent.Bounds;
            var switchBounds=GetButton(standard,"Advanced mode").Bounds;
            var windowBounds=window.Bounds;
            IntPtr windowHandle=window.Handle;
            GetButton(standard,"Advanced mode").PerformClick();
            var advanced=Active(window);
            Check(advanced is Wizard,"Advanced is not active.");
            Check(advanced.LocationText==selected && PathBox(advanced).Parent.Bounds==standardPathBounds,"Mode switch moved or lost the selected path.");
            Check(GetButton(advanced,"Standard mode").Bounds==switchBounds && window.Bounds==windowBounds && window.Handle==windowHandle,"Mode switch moved or recreated the native window.");
            Preview(advanced,expected);
            string drive=Path.GetPathRoot(Environment.SystemDirectory);
            PathBox(advanced).Text=Install.PreviewLocation(drive);
            Preview(advanced,Path.Combine(drive,"STALKER"));
            GetButton(advanced,"Standard mode").PerformClick();
            Check(Active(window)==standard && standard.LocationText==Path.Combine(drive,"STALKER"),"Returning to Standard lost selected drive.");
            Preview(standard,Path.Combine(drive,"STALKER"));
            for(int i=0;i<3;i++)
            {
                GetButton(standard,"Advanced mode").PerformClick();
                Check(Active(window)==advanced,"Advanced view was recreated.");
                GetButton(advanced,"Standard mode").PerformClick();
                Check(Active(window)==standard,"Standard view was recreated.");
            }
            // A slow result for an earlier path must not overwrite later input.
            textbox.Text=selected;
            textbox.Text="invalid";
            Application.DoEvents();
            Check(!GetButton(standard,"Check files").Enabled,"Invalid path allowed installation.");
            textbox.Text=selected;
            Preview(standard,expected);
            Wait(()=>GetButton(standard,"Check files").Enabled);
            Preview(standard,expected);
            Check(!Directory.Exists(selected),"Preview created folders.");
            GetButton(standard,"Advanced mode").PerformClick();
            var tools=Body(advanced).Controls.OfType<Button>().Single(b=>b.Text.StartsWith("Tools"));
            tools.PerformClick();
            Check(Body(advanced).Controls.OfType<Panel>().SelectMany(p=>p.Controls.OfType<Button>()).Any(b=>b.Visible && b.Text.StartsWith("Maintenance")),"Advanced tools failed to open.");
            tools.PerformClick();
            GetButton(advanced,"Standard mode").PerformClick();
            Check(Active(window)==standard,"Advanced return failed.");
            window.Close();
        }
        Console.WriteLine("PASS Windows single-window mode switching and destination previews");
    }
}
