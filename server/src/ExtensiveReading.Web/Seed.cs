namespace ExtensiveReading.Web;

/// <summary>Class names of SEED Design's action button (wwwroot/seed/action-button.css).</summary>
public static class Seed
{
    public const string Primary = Button + "brandSolid" + Large;
    public const string Secondary = Button + "neutralWeak" + Large;
    public const string Small = Button + "neutralWeak" + SmallSize;
    public const string Ghost = Button + "ghost" + SmallSize;
    public const string IconOnly = Button + "ghost seed-action-button--size_medium seed-action-button--layout_iconOnly seed-action-button--size_medium-layout_iconOnly";

    private const string Button = "seed-action-button seed-action-button--variant_";
    private const string Large = " seed-action-button--size_large seed-action-button--layout_withText seed-action-button--size_large-layout_withText";
    private const string SmallSize = " seed-action-button--size_small seed-action-button--layout_withText seed-action-button--size_small-layout_withText";
}
