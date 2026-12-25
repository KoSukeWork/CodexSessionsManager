using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Media;

namespace CodexHistory;

public enum Appearance { System, Light, Dark }

internal static class Themes
{
    public static string PreferencePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexHistory", "appearance.txt");

    public static Appearance Load(string path)
    {
        try
        {
            if (File.Exists(path) && Enum.TryParse<Appearance>(File.ReadAllText(path).Trim(), out var choice)
                && Enum.IsDefined(choice)) return choice;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return Appearance.System;
    }

    public static void Save(string path, Appearance choice)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, choice.ToString());
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public static bool IsDark(Appearance choice)
    {
        if (choice != Appearance.System) return choice == Appearance.Dark;
        try
        {
            const string key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
            return Registry.GetValue(key, "AppsUseLightTheme", 1) is 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    // The native theme also covers the title bar, edit menus, tooltips and scrollbars.
    public static void Apply(Window window, bool dark)
    {
#pragma warning disable WPF0001 // WPF marks programmatic Fluent theme switching as experimental in .NET 10.
        Application.Current.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
        void Brush(string name, string day, string night)
        {
            var color = (Color)ColorConverter.ConvertFromString(dark ? night : day);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            window.Resources[name] = brush;
        }

        Brush("Canvas",      "#FFFFFF", "#191B20");
        Brush("Sidebar",     "#F6F7FA", "#131519");
        Brush("Surface",     "#FFFFFF", "#202329");
        Brush("Line",        "#E1E6EC", "#2E323A");
        Brush("Outline",     "#D6DDE7", "#393F49");
        Brush("Ink",         "#1D2636", "#EEF1F6");
        Brush("Body",        "#243049", "#DEE3EC");
        Brush("Muted",       "#606D82", "#ABB5C5");
        Brush("Subtle",      "#69768B", "#9DA9BC");
        Brush("Accent",      "#2759CA", "#8FB7FF");
        Brush("OnAccent",    "#FFFFFF", "#102446");
        Brush("Focus",       "#638BD6", "#759FEC");
        Brush("TabTrack",    "#E8ECF2", "#1F2229");
        Brush("TabChecked",  "#FFFFFF", "#343A46");
        Brush("Hover",       "#EBEFF5", "#252930");
        Brush("HoverTint",   "#120F2958", "#14FFFFFF");
        Brush("PressTint",   "#23112750", "#20FFFFFF");
        Brush("Selected",    "#DFEAFF", "#243956");
        Brush("SelectedInk", "#154390", "#C8DEFF");
        Brush("UserCard",    "#F0F5FC", "#232C3B");
        Brush("Label",       "#2055AD", "#A6C6FF");
        Brush("Warning",     "#91510C", "#F5C581");
        Brush("Danger",      "#AB2230", "#FFA6AB");
        Brush("DangerFill",  "#B42332", "#B82D3B");
        Brush("DangerTint",  "#FFF0F1", "#40252A");
        Brush("Mark",        "#77A5FA", "#5185D6");
        Brush("ScrollThumb", "#BBC3D0", "#474F5C");
        Brush("ScrollHover", "#8B98AE", "#738199");
    }
}
