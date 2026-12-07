using Godot;
using STS2Mobile.Launcher.Components;

namespace STS2Mobile.Launcher.Sections;

internal sealed partial class CodeSection
{
    private static readonly CompactButtonDetailLabelSpec CompactCodeSubmitLabels =
        CompactButtonDetailLabelSpec.Default(
            "CompactCodeSubmitBody",
            "CompactCodeSubmitTitle",
            "CompactCodeSubmitDetail"
        );

    private static string CompactCodeSubmitText()
        => "Verify Code\nSubmit once";

    private static Button CreateCodeSubmitButton(float scale, bool compact)
    {
        var button = new StyledButton(
            compact ? CompactCodeSubmitText() : "Verify Code",
            scale,
            fontSize: compact
                ? LauncherSectionMetrics.CodeSubmitFontSize
                : LauncherSectionMetrics.PrimaryButtonFontSize,
            height: CodeInputHeight(compact)
        );
        button.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        LauncherButtonStyles.ApplyPrimaryAction(button, scale);
        SetCompactCodeSubmitButtonText(button, button.Text, scale, compact);
        if (compact)
            UseDarkTextOnFilledButton(button);
        return button;
    }

    // The compact two-line labels are built with light text, which is nearly unreadable on
    // this filled orange button. Give them the same dark ink the button's own text uses.
    private static void UseDarkTextOnFilledButton(Button button)
    {
        var body = button.GetNodeOrNull<VBoxContainer>(new NodePath("CompactCodeSubmitBody"));
        if (body == null)
            return;

        var title = body.GetNodeOrNull<Label>(new NodePath("CompactCodeSubmitTitle"));
        var detail = body.GetNodeOrNull<Label>(new NodePath("CompactCodeSubmitDetail"));
        title?.AddThemeColorOverride(LauncherViewLayoutMetrics.ThemeFontColor, LauncherComponentTheme.DarkInk);
        // Slightly see-through ink keeps the second line quieter than the title.
        detail?.AddThemeColorOverride(LauncherViewLayoutMetrics.ThemeFontColor, new Color(LauncherComponentTheme.DarkInk, 0.78f));
    }

    private static void SetCompactCodeSubmitButtonText(
        Button button,
        string text,
        float scale,
        bool compact
    )
        => CompactButtonDetailLabels.Apply(
            button,
            text,
            scale,
            compact,
            CompactCodeSubmitLabels
        );
}
