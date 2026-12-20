using System;
using System.Windows.Forms;
using System.Linq;

static class Smoke
{
    public static void CheckWindow()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using (var window = new Wizard())
        {
            window.Show();
            if (!window.Controls.OfType<Button>().Any(b => b.Text.StartsWith("Install G.A.M.M.A.")))
                throw new Exception("Missing primary Install button.");
            var body = window.Controls.OfType<Panel>().First();
            var adv = body.Controls.OfType<Button>().FirstOrDefault(b => b.Text.StartsWith("Advanced"));
            if (adv == null)
                throw new Exception("Missing Advanced toggle button.");
            adv.PerformClick();
            if (!body.Controls.OfType<Panel>().SelectMany(p => p.Controls.OfType<Button>()).Any(b => b.Text.StartsWith("Maintenance")))
                throw new Exception("Advanced panel did not open Maintenance button.");
            window.Close();
        }
        Console.WriteLine("PASS Windows plug-and-play setup window");
    }
}
