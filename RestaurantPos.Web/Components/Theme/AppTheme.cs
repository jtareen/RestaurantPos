using MudBlazor;

namespace RestaurantPos.Web.Components.Theme;

public static class AppTheme
{
    public static readonly MudTheme Default = new()
    {
        PaletteLight = new PaletteLight
        {
            // Accent — brand orange. Primary actions only.
            Primary = "#F97316",
            PrimaryDarken = "#E45F07",
            PrimaryLighten = "#FD9247",
            PrimaryContrastText = "#FFFFFF",

            // Secondary — blue. Supporting actions that aren't the main one
            // on the page: export, filter, view detail, secondary confirm.
            Secondary = "#3B67E4",
            SecondaryDarken = "#2A4FC4",
            SecondaryLighten = "#6B8EEC",
            SecondaryContrastText = "#FFFFFF",

            // Tertiary — the near-black Secondary used to be, kept for
            // neutral/dismiss actions so nothing that relied on it is lost.
            Tertiary = "#1C2530",
            TertiaryDarken = "#12161C",
            TertiaryLighten = "#394654",
            TertiaryContrastText = "#FFFFFF",

            Background = "#F5F7F9",
            Surface = "#FFFFFF",
            AppbarBackground = "#FFFFFF",
            AppbarText = "#12161C",
            DrawerBackground = "#FFFFFF",
            DrawerText = "#12161C",
            DrawerIcon = "#5B6672",

            TextPrimary = "#12161C",
            TextSecondary = "#5B6672",

            Divider = "#E3E7EC",
            TableLines = "#E3E7EC",
            LinesDefault = "#E3E7EC",
            ActionDefault = "#5B6672",

            Success = "#15803D",
            SuccessDarken = "#116A33",
            SuccessLighten = "#22A155",
            SuccessContrastText = "#FFFFFF",

            Warning = "#B45309",
            WarningDarken = "#8F4207",
            WarningLighten = "#D97B1F",
            WarningContrastText = "#FFFFFF",

            Error = "#B91C1C",
            ErrorDarken = "#991616",
            ErrorLighten = "#D93A3A",
            ErrorContrastText = "#FFFFFF",

            // Shifted from #1D4ED8 to a cyan-leaning blue so informational
            // alerts stay distinguishable from Secondary buttons.
            Info = "#0369A1",
            InfoDarken = "#025482",
            InfoLighten = "#0C87C7",
            InfoContrastText = "#FFFFFF",

            GrayDefault = "#6B7280"
        },
        LayoutProperties = new LayoutProperties
        {
            DefaultBorderRadius = "10px",
            DrawerWidthLeft = "256px"
        },
        Typography = new Typography
        {
            Default = new DefaultTypography
            {
                FontFamily = ["IBM Plex Sans", "sans-serif"],
                FontSize = "0.9rem",
                LineHeight = "1.5"
            },
            H5 = new H5Typography { FontFamily = ["IBM Plex Sans", "sans-serif"], FontWeight = "600", FontSize = "1.35rem" },
            H6 = new H6Typography { FontFamily = ["IBM Plex Sans", "sans-serif"], FontWeight = "600", FontSize = "1.05rem" },
            Button = new ButtonTypography { FontFamily = ["IBM Plex Sans", "sans-serif"], FontWeight = "500", TextTransform = "none" },
            Subtitle2 = new Subtitle2Typography { FontFamily = ["IBM Plex Sans", "sans-serif"], FontWeight = "600", FontSize = "0.75rem", LetterSpacing = "0.06em" }
        }
    };
}