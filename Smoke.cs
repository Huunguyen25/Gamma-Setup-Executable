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
            if (!window.Controls.OfType<Button>().Any(b => b.Text.StartsWith("Check sources")))
                throw new Exception("Missing review action.");
            var body = window.Controls.OfType<Panel>().First();
            if (!body.Controls.OfType<Button>().Any(b => b.Text.StartsWith("Maintenance")))
                throw new Exception("Missing maintenance button.");
            var play = body.Controls.OfType<Button>().FirstOrDefault(b => b.Text.StartsWith("Play"));
            if (play == null || play.Enabled)
                throw new Exception("Play button must be disabled without a verified installation.");
            window.Close();
        }
        Console.WriteLine("PASS Windows source review window");
    }
}
