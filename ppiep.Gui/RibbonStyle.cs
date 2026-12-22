using System;
using System.Reflection;
using System.Windows;
using System.Windows.Media;

namespace ppiep.Gui;

public sealed class RibbonStyleSnapshot
{
    public string FontFamily { get; private init; } = Core.RibbonPlan.DefaultFontFamily;
    public double LabelFontSize { get; private init; } = Core.RibbonPlan.DefaultLabelFontSize;
    public Brush? Foreground { get; private init; }
    public Brush? PanelTitleForeground { get; private init; }
    public double LargeIcon { get; private init; } = Core.RibbonPlan.DefaultLargeIcon;
    public double SmallIcon { get; private init; } = Core.RibbonPlan.DefaultSmallIcon;
    public bool Learned { get; private init; }

    public static RibbonStyleSnapshot Default { get; } = new();

        public static RibbonStyleSnapshot Learn(object? ribbon)
    {
        if (ribbon == null) return Default;
        try
        {
            var tabs = Get(ribbon, "Tabs") as System.Collections.IEnumerable;
            if (tabs == null) return Default;

            int tabBudget = 40;
            foreach (var tab in tabs)
            {
                if (tab == null || --tabBudget < 0) break;
                var panels = Get(tab, "Panels") as System.Collections.IEnumerable;
                if (panels == null) continue;
                int panelBudget = 20;
                foreach (var panel in panels)
                {
                    if (panel == null || --panelBudget < 0) break;
                    var source = Get(panel, "Source") ?? panel;
                    var items = Get(source, "Items") as System.Collections.IEnumerable;
                    if (items == null) continue;
                    int itemBudget = 40;
                    foreach (var item in items)
                    {
                        if (item == null || --itemBudget < 0) break;
                        var snapshot = FromControl(item);
                        if (snapshot != null) return snapshot;
                    }
                }
            }
        }
        catch
        {
        }
        return Default;
    }

    private static RibbonStyleSnapshot? FromControl(object control)
    {
        if (control is not DependencyObject) return null;
        try
        {
            var family = Get(control, "FontFamily") as FontFamily;
            var size = Get(control, "FontSize");
            var fore = Get(control, "Foreground") as Brush;

            if (family == null && size == null) return null;

            double labelSize = Core.RibbonPlan.DefaultLabelFontSize;
            if (size is double d && d >= 8 && d <= 24) labelSize = d;
            string fontName = family?.Source ?? Core.RibbonPlan.DefaultFontFamily;

            return new RibbonStyleSnapshot
            {
                FontFamily = fontName,
                LabelFontSize = labelSize,
                Foreground = fore,
                PanelTitleForeground = fore,
                Learned = true,
            };
        }
        catch
        {
            return null;
        }
    }

    private static object? Get(object target, string property)
    {
        try
        {
            var t = target.GetType();
            var p = t.GetProperty(property, BindingFlags.Public | BindingFlags.Instance);
            if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(target);
            var f = t.GetField(property, BindingFlags.Public | BindingFlags.Instance);
            return f?.GetValue(target);
        }
        catch
        {
            return null;
        }
    }
}