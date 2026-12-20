using System;
using System.Windows.Forms;
using System.Linq;

static class Smoke
{
    public static void CheckWindow()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using(var window=new Wizard())
        {
            window.Show();
            if(!window.Controls.OfType<Button>().Any(b=>b.Text.StartsWith("Check sources")))
                throw new Exception("Missing review action.");
            window.Close();
        }
        Console.WriteLine("PASS Windows source review window");
    }
}
