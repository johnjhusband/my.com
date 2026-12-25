using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace MyDot;

// Shared colours (with high-contrast fallbacks), control styling and the tray/window icon.
/// <summary>Palette and styling helpers; colours switch to system colours when Windows high contrast is on.</summary>
internal static class AppTheme
{
    private static bool HighContrast => SystemInformation.HighContrast;
    internal static Color Page => HighContrast ? SystemColors.Control : Color.FromArgb(242, 246, 251);
    internal static Color Surface => HighContrast ? SystemColors.Window : Color.White;
    internal static Color Ink => HighContrast ? SystemColors.WindowText : Color.FromArgb(25, 45, 70);
    internal static Color Muted => HighContrast ? SystemColors.WindowText : Color.FromArgb(73, 92, 113);
    internal static Color Accent => HighContrast ? SystemColors.Highlight : Color.FromArgb(27, 85, 151);
    internal static Color OnAccent => HighContrast ? SystemColors.HighlightText : Color.White;
    internal static Color Hero => HighContrast ? SystemColors.Control : Color.FromArgb(22, 46, 73);
    internal static Color OnHero => HighContrast ? SystemColors.ControlText : Color.White;
    internal static Color Attention => HighContrast ? SystemColors.Highlight : Color.FromArgb(255, 238, 193);
    internal static Color OnAttention => HighContrast ? SystemColors.HighlightText : Color.FromArgb(99, 61, 0);

    /// <summary>Recursively styles a control tree. Control.Tag selects the role: "page", "hero", "muted" (labels) or "primary" (buttons); everything else uses the surface style.</summary>
    internal static void Apply(Control control)
    {
        control.ForeColor = Ink;
        control.BackColor = (control.Tag as string) switch
        {
            "page" => Page,
            "hero" => Hero,
            _ => Surface
        };
        if (control is Label)
        {
            control.BackColor = Color.Transparent;
            control.ForeColor = (control.Tag as string) switch
            {
                "hero" => OnHero,
                "muted" => Muted,
                _ => Ink
            };
        }
        if (control is Button button)
        {
            var primary = button.Tag as string == "primary";
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = Accent;
            button.BackColor = primary ? Accent : Surface;
            button.ForeColor = primary ? OnAccent : Accent;
            button.FlatAppearance.MouseOverBackColor = HighContrast ? SystemColors.Highlight : Color.FromArgb(219, 233, 250);
            button.FlatAppearance.MouseDownBackColor = HighContrast ? SystemColors.Highlight : Color.FromArgb(194, 215, 241);
            if (primary)
            {
                button.FlatAppearance.MouseOverBackColor = HighContrast ? SystemColors.Highlight : Color.FromArgb(20, 66, 122);
                button.FlatAppearance.MouseDownBackColor = HighContrast ? SystemColors.Highlight : Color.FromArgb(14, 48, 91);
            }
            button.Cursor = Cursors.Hand;
        }
        if (control is RichTextBox rich) rich.BorderStyle = BorderStyle.None;
        if (control is ListView list) list.BorderStyle = BorderStyle.None;
        foreach (Control child in control.Controls) Apply(child);
    }

    /// <summary>Draws a 32x32 app icon with a state badge ("square", "bars", "diamond", "ring"; anything else is a dot) and returns an independent copy the caller owns.</summary>
    internal static Icon CreateIcon(string badge = "dot")
    {
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            using var blue = new SolidBrush(Color.FromArgb(27, 85, 151));
            using var white = new SolidBrush(Color.White);
            using var amber = new SolidBrush(Color.FromArgb(255, 200, 72));
            using var dark = new SolidBrush(Color.FromArgb(30, 30, 30));
            graphics.FillEllipse(blue, 1, 1, 30, 30);
            graphics.FillEllipse(white, 7, 7, 18, 14);
            graphics.FillPolygon(white, new[] { new Point(9, 17), new Point(9, 26), new Point(17, 18) });
            // The badge differs by SHAPE as well as colour so the state reads without telling red from green.
            switch (badge)
            {
                case "square": graphics.FillRectangle(white, 17, 19, 14, 13); graphics.FillRectangle(dark, 19, 21, 10, 9); break;
                case "bars": graphics.FillRectangle(amber, 18, 19, 5, 13); graphics.FillRectangle(amber, 26, 19, 5, 13); break;
                case "diamond": graphics.FillPolygon(white, new[] { new Point(24, 18), new Point(31, 25), new Point(24, 32), new Point(17, 25) }); graphics.FillPolygon(dark, new[] { new Point(24, 21), new Point(28, 25), new Point(24, 29), new Point(20, 25) }); break;
                case "ring": graphics.FillEllipse(white, 18, 20, 12, 12); graphics.FillEllipse(blue, 21, 23, 6, 6); break;
                default: graphics.FillEllipse(amber, 19, 21, 10, 10); break;
            }
        }
        var handle = bitmap.GetHicon();
        try { using var icon = Icon.FromHandle(handle); return (Icon)icon.Clone(); }
        finally { DestroyIcon(handle); }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
}
