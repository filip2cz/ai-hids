using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using AiHids.Core;

namespace AiHids.Tray;

public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly AiHidsPaths _paths;
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _trayIcon;
    private DashboardForm? _dashboardForm;

    public TrayApplicationContext(AiHidsPaths paths, bool startMinimized, bool openConsentOnStart)
    {
        _paths = paths;
        _trayIcon = CreateShieldIcon();

        var menu = new ContextMenuStrip();
        menu.Items.Add("Otevřít přehled AI-HIDS...", null, (_, _) => ShowDashboard());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Spustit sběr nyní", null, async (_, _) =>
        {
            DashboardForm dash = EnsureDashboard();
            await dash.RunCollectAsync();
        });
        menu.Items.Add("Analyzovat čekající frontu", null, async (_, _) =>
        {
            DashboardForm dash = EnsureDashboard();
            await dash.RunAnalyzePendingAsync();
        });
        menu.Items.Add("Otevřít poslední report", null, (_, _) =>
        {
            DashboardForm dash = EnsureDashboard();
            dash.OpenLatestReport();
        });
        menu.Items.Add("Porovnat poslední dva snímky (Diff)", null, (_, _) =>
        {
            DashboardForm dash = EnsureDashboard();
            dash.OpenLatestDiff();
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Souhlas s OpenAI & Audit redakce...", null, (_, _) =>
        {
            DashboardForm dash = EnsureDashboard();
            dash.OpenConsentDialog();
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Ukončit", null, (_, _) => ExitApp());

        _notifyIcon = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = "AI-HIDS (Windows 11 Monitoring)",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => ShowDashboard();

        if (openConsentOnStart)
        {
            using var consent = new ConsentAuditForm(_paths);
            consent.ShowDialog();
        }

        if (!startMinimized && !openConsentOnStart)
        {
            ShowDashboard();
        }
    }

    private DashboardForm EnsureDashboard()
    {
        if (_dashboardForm is null || _dashboardForm.IsDisposed)
        {
            _dashboardForm = new DashboardForm(_paths, ShowBalloon);
            _dashboardForm.FormClosing += (_, e) =>
            {
                if (e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    _dashboardForm.Hide();
                }
            };
        }
        return _dashboardForm;
    }

    private void ShowDashboard()
    {
        DashboardForm dash = EnsureDashboard();
        dash.RefreshView();
        if (!dash.Visible)
        {
            dash.Show();
        }
        if (dash.WindowState == FormWindowState.Minimized)
        {
            dash.WindowState = FormWindowState.Normal;
        }
        dash.Activate();
    }

    private void ShowBalloon(string text, ToolTipIcon icon)
    {
        _notifyIcon.ShowBalloonTip(4000, "AI-HIDS", text, icon);
    }

    private void ExitApp()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _trayIcon.Dispose();
        _dashboardForm?.Dispose();
        ExitThread();
    }

    private static Icon CreateShieldIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using Graphics g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        Point[] shield =
        [
            new(16, 2),
            new(28, 7),
            new(27, 17),
            new(16, 30),
            new(5, 17),
            new(4, 7)
        ];

        using var fill = new SolidBrush(Color.FromArgb(24, 90, 157));
        using var border = new Pen(Color.White, 2f);
        g.FillPolygon(fill, shield);
        g.DrawPolygon(border, shield);

        using var font = new Font("Segoe UI", 9f, FontStyle.Bold);
        using var textBrush = new SolidBrush(Color.White);
        g.DrawString("H", font, textBrush, new PointF(9.5f, 8f));

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
