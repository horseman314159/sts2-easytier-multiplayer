using Godot;
using MegaCrit.Sts2.Core.Nodes.Screens.Settings;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierSettingsEntrypoints
{
    private const string ButtonName = "Sts2EasyTierNodeSettingsButton";
    // Match the General tab's own layout so this entry hides with that tab.
    private const string GeneralRows = "ScrollContainer/Mask/Clipper/GeneralSettings/VBoxContainer";

    internal static Button MakeButton()
    {
        var button = new Button
        {
            Name = ButtonName,
            Text = "EasyTier 节点设置",
            TooltipText = "调整启用的引导地址。下一次创建或加入远程房间时生效。"
        };
        button.AddThemeFontOverride("font", EasyTierNetworkHud.CreateHudFont());
        button.Pressed += () => EasyTierNodeSettings.Show();
        return button;
    }

    internal static void EnsureSettingsButton(NSettingsScreen settings)
    {
        if (!settings.IsNodeReady() || !settings.IsVisibleInTree()
            || settings.GetNodeOrNull<VBoxContainer>(GeneralRows) is not { } rows
            || rows.GetNodeOrNull<Button>(ButtonName) is not null) return;

        var button = MakeButton();
        button.CustomMinimumSize = new Vector2(320, 52);
        button.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        button.AddThemeFontSizeOverride("font_size", 24);
        rows.AddChild(button);
        rows.MoveChild(button, Math.Min(rows.GetChildCount() - 1, 1));

        // Native controller links otherwise skip newly inserted rows.
        if (rows.GetNodeOrNull<Control>("LanguageLine/DisplayDropdownAnchor") is { } language)
        {
            if (language.GetNodeOrNull<Control>(language.FocusNeighborBottom) is { } next
                && !ReferenceEquals(next, language) && !ReferenceEquals(next, button))
            {
                button.FocusNeighborBottom = next.GetPath();
                next.FocusNeighborTop = button.GetPath();
            }
            button.FocusNeighborTop = language.GetPath();
            language.FocusNeighborBottom = button.GetPath();
        }
    }
}
