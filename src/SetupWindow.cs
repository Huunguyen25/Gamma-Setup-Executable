using System;
using System.Drawing;
using System.Windows.Forms;
using System.Threading.Tasks;
using System.Linq;

// One native window for the whole installer. The two views stay alive; switching
// never opens a modal window, recreates a form, or resets the selected destination.
sealed class SetupWindow : Form
{
    readonly Standard.Wizard standard;
    Wizard advanced;
    SetupView current;

    public SetupWindow(bool refreshSources = true)
    {
        Text = "GAMMA Setup";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size(770, 565);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Wizard.Bg;
        DoubleBuffered = true;
        standard = new Standard.Wizard(refreshSources);
        standard.SwitchRequested += () => Switch(true);
        standard.Dock = DockStyle.Fill;
        current = standard;
        Controls.Add(standard);
        FormClosing += (o,e) => { if (!current.AllowClose()) e.Cancel = true; };
        // Paint Standard first; prepare Advanced once the message loop is running.
        Shown += (o,e) => BeginInvoke(new Action(() => { if(!IsDisposed) EnsureAdvanced(); }));
    }

    void EnsureAdvanced()
    {
        if(advanced!=null) return;
        advanced=new Wizard { Visible=false, Dock=DockStyle.Fill };
        advanced.SwitchRequested += () => Switch(false);
        Controls.Add(advanced);
    }
    void Switch(bool toAdvanced)
    {
        var previous = current;
        SuspendLayout();
        try
        {
            if(toAdvanced) EnsureAdvanced();
            SetupView target = toAdvanced ? (SetupView)advanced : standard;
            if (target == previous) return;
            target.SetLocation(previous.LocationText, previous.LegacySelection);
            current = target;
            target.BringToFront();
            target.Show();
            previous.Hide();
        }
        finally { ResumeLayout(false); }
    }
}

abstract class SetupView : UserControl
{
    int probeGeneration;
    public event Action SwitchRequested;
    public abstract string LocationText { get; }
    public abstract bool LegacySelection { get; }
    public abstract void SetLocation(string input, bool legacy);
    public abstract bool AllowClose();
    protected void SwitchMode() => SwitchRequested?.Invoke();

    protected SetupView()
    {
        AutoScaleMode = AutoScaleMode.None;
        Size = new Size(770,565);
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        VisibleChanged += (o,e) => { if(!Visible) CancelLocationCheck(); };
    }
    protected void CancelLocationCheck() { ++probeGeneration; }

    // Artifacts and local drive checks may touch slow storage. Debounce edits, run
    // checks on a worker, and never let an old result overwrite a newer preview.
    protected async void ProbeLocation<T>(Func<T> check, Action<T> success, Action<Exception> failure)
    {
        int generation = ++probeGeneration;
        if (!Visible || !IsHandleCreated || IsDisposed) return;
        try
        {
            await Task.Delay(120);
            if (generation != probeGeneration || IsDisposed || !Visible) return;
            T result = await Task.Run(check);
            if (generation == probeGeneration && !IsDisposed && Visible) success(result);
        }
        catch (Exception ex)
        {
            if (generation == probeGeneration && !IsDisposed && Visible) failure(ex);
        }
    }

    protected static void ClearPage(Panel body, params Control[] retained)
    {
        foreach (Control c in retained)
            if (c.Parent != null) c.Parent.Controls.Remove(c);
        foreach (Control c in body.Controls.Cast<Control>().ToArray()) c.Dispose();
    }
}

sealed class BufferedPanel : Panel
{
    public BufferedPanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }
}
