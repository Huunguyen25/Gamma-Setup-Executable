using System;
using System.Windows.Forms;
using System.Linq;
using System.IO;

static class Smoke
{
    public static void CheckWindow()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using(var standard=new Standard.Wizard(false))
        {
            standard.Show();
            var body=standard.Controls.OfType<Panel>().First();
            if(!body.Controls.OfType<Label>().Any(l=>l.Text=="Standard installation") ||
               !body.Controls.OfType<Button>().Any(b=>b.Text.StartsWith("Advanced independent installation")))
                throw new Exception("Standard default or Advanced mode missing.");
            var textbox=body.Controls.OfType<Panel>().SelectMany(p=>p.Controls.OfType<TextBox>()).Single();
            var selected=Path.Combine(Path.GetPathRoot(Environment.SystemDirectory),"GammaSmoke-"+Guid.NewGuid().ToString("N"));
            textbox.Text=selected;
            var expected=Path.Combine(selected,"STALKER");
            if(!body.Controls.OfType<Label>().Any(l=>l.Text.Contains(expected) && l.Text.Contains(".gamma-cache")))
                throw new Exception("Standard typed-path preview did not resolve to STALKER.");
            standard.Close();
        }
        using (var window = new Wizard())
        {
            window.Show();
            if (!window.Controls.OfType<Button>().Any(b => b.Text.StartsWith("Install G.A.M.M.A.")))
                throw new Exception("Missing primary Install button.");
            var body = window.Controls.OfType<Panel>().First();
            var textbox=body.Controls.OfType<Panel>().SelectMany(p=>p.Controls.OfType<TextBox>()).Single();
            var selected=Path.GetPathRoot(Environment.SystemDirectory);
            textbox.Text=selected;
            if(!body.Controls.OfType<Label>().Any(l=>l.Text.Contains(Path.Combine(selected,"STALKER")) && l.Text.Contains(".gamma-cache")))
                throw new Exception("Advanced drive-root preview did not resolve to STALKER.");
            var adv = body.Controls.OfType<Button>().FirstOrDefault(b => b.Text.StartsWith("Advanced"));
            if (adv == null)
                throw new Exception("Missing Advanced toggle button.");
            adv.PerformClick();
            if (!body.Controls.OfType<Panel>().SelectMany(p => p.Controls.OfType<Button>()).Any(b => b.Text.StartsWith("Maintenance")))
                throw new Exception("Advanced panel did not open Maintenance button.");
            var standardBack=window.Controls.OfType<Button>().SingleOrDefault(b=>b.Text.Contains("Standard"));
            if(standardBack==null) throw new Exception("Advanced return to Standard missing.");
            standardBack.PerformClick();
            if(window.Visible) throw new Exception("Advanced return did not close the modal.");
            window.Close();
        }
        Console.WriteLine("PASS Windows plug-and-play setup window");
    }
}
