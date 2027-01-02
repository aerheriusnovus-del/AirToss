using System.Runtime.CompilerServices;
using AirToss.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace AirToss.UI;

public static class UiLocalizer
{
    private sealed record PropRule(Type OwnerType, Func<DependencyObject, object?> Get, Action<DependencyObject, string> Set);

    private static readonly PropRule[] Rules =
    [
        new(typeof(TextBlock), o => ((TextBlock)o).Text, (o, v) => ((TextBlock)o).Text = v),
        new(typeof(TextBox), o => ((TextBox)o).Header, (o, v) => ((TextBox)o).Header = v),
        new(typeof(TextBox), o => ((TextBox)o).PlaceholderText, (o, v) => ((TextBox)o).PlaceholderText = v),
        new(typeof(PasswordBox), o => ((PasswordBox)o).Header, (o, v) => ((PasswordBox)o).Header = v),
        new(typeof(PasswordBox), o => ((PasswordBox)o).PlaceholderText, (o, v) => ((PasswordBox)o).PlaceholderText = v),
        new(typeof(ToggleSwitch), o => ((ToggleSwitch)o).Header, (o, v) => ((ToggleSwitch)o).Header = v),
        new(typeof(ToggleSwitch), o => ((ToggleSwitch)o).OnContent, (o, v) => ((ToggleSwitch)o).OnContent = v),
        new(typeof(ToggleSwitch), o => ((ToggleSwitch)o).OffContent, (o, v) => ((ToggleSwitch)o).OffContent = v),
        new(typeof(ComboBox), o => ((ComboBox)o).Header, (o, v) => ((ComboBox)o).Header = v),
        new(typeof(NumberBox), o => ((NumberBox)o).Header, (o, v) => ((NumberBox)o).Header = v),
        new(typeof(Slider), o => ((Slider)o).Header, (o, v) => ((Slider)o).Header = v),
        new(typeof(TimePicker), o => ((TimePicker)o).Header, (o, v) => ((TimePicker)o).Header = v),
        new(typeof(DatePicker), o => ((DatePicker)o).Header, (o, v) => ((DatePicker)o).Header = v),
        new(typeof(ContentControl), o => o is ContentControl { Content: string s } ? s : null, (o, v) => ((ContentControl)o).Content = v),
        new(typeof(InfoBar), o => ((InfoBar)o).Title, (o, v) => ((InfoBar)o).Title = v),
        new(typeof(InfoBar), o => ((InfoBar)o).Message, (o, v) => ((InfoBar)o).Message = v),
        new(typeof(MenuFlyoutItem), o => ((MenuFlyoutItem)o).Text, (o, v) => ((MenuFlyoutItem)o).Text = v),
        new(typeof(MenuFlyoutSubItem), o => ((MenuFlyoutSubItem)o).Text, (o, v) => ((MenuFlyoutSubItem)o).Text = v),
        new(typeof(MenuBarItem), o => ((MenuBarItem)o).Title, (o, v) => ((MenuBarItem)o).Title = v),
    ];

    private static readonly ConditionalWeakTable<DependencyObject, Dictionary<string, string>> Originals = new();

    public static void Apply(DependencyObject? root)
    {
        if (root is null) return;
        var visited = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        Walk(root, visited);
    }

    private static void Walk(DependencyObject node, HashSet<DependencyObject> visited)
    {
        if (!visited.Add(node)) return;
        ApplyToNode(node);
        if (node is Button button)
        {
            WalkFlyout(button.Flyout, visited);
        }
        if (node is FrameworkElement element)
        {
            WalkFlyout(element.ContextFlyout, visited);
        }
        foreach (DependencyObject child in ChildrenOf(node))
        {
            Walk(child, visited);
        }
    }

    private static void WalkFlyout(FlyoutBase? flyout, HashSet<DependencyObject> visited)
    {
        if (flyout is null) return;
        if (flyout is MenuFlyout menu)
        {
            foreach (var item in menu.Items)
            {
                if (item is DependencyObject dep) Walk(dep, visited);
            }
            return;
        }
        if (flyout is Flyout { Content: DependencyObject content })
        {
            Walk(content, visited);
        }
    }

    private static IEnumerable<DependencyObject> ChildrenOf(DependencyObject node)
    {
        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is not null) yield return child;
        }
        if (node is Microsoft.UI.Xaml.Controls.Panel panel)
        {
            foreach (var child in panel.Children)
            {
                if (child is not null) yield return child;
            }
        }
        else if (node is ItemsControl { Items: not null } items)
        {
            foreach (var item in items.Items)
            {
                if (item is DependencyObject dep) yield return dep;
            }
        }
        if (node is ContentControl { Content: DependencyObject contentDep })
        {
            yield return contentDep;
        }

    }

    private static void ApplyToNode(DependencyObject node)
    {
        var saved = Originals.GetValue(node, _ => new Dictionary<string, string>(StringComparer.Ordinal));

        for (int i = 0; i < Rules.Length; i++)
        {
            var rule = Rules[i];
            if (!rule.OwnerType.IsInstanceOfType(node)) continue;
            string key = "prop-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!saved.TryGetValue(key, out var original))
            {
                if (rule.Get(node) is string value && !string.IsNullOrWhiteSpace(value))
                {
                    original = L.CanonicalKey(value);
                    saved[key] = original;
                }
                else continue;
            }
            rule.Set(node, L.Z(original));
        }

        if (ToolTipService.GetToolTip(node) is string tip && !string.IsNullOrWhiteSpace(tip))
        {
            const string tipKey = "__tooltip";
            if (!saved.TryGetValue(tipKey, out var origTip)) saved[tipKey] = origTip = L.CanonicalKey(tip);
            ToolTipService.SetToolTip(node, L.Z(origTip));
        }
        string autoName = AutomationProperties.GetName(node);
        if (!string.IsNullOrWhiteSpace(autoName))
        {
            const string autoKey = "__automation_name";
            if (!saved.TryGetValue(autoKey, out var origAuto)) saved[autoKey] = origAuto = L.CanonicalKey(autoName);
            AutomationProperties.SetName(node, L.Z(origAuto));
        }
    }
}
