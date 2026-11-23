using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using NovelTranslator.Core.Settings;

namespace NovelTranslator.App;

public static class CustomFontRegistry
{
    private static readonly Dictionary<string, string?> RegisteredFontPaths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object RegistryLock = new();

    public static bool TryRegisterFontFile(string filePath, out string? familyName)
    {
        familyName = null;
        if (Application.Current == null || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
        }
        catch
        {
            return false;
        }

        lock (RegistryLock)
        {
            if (RegisteredFontPaths.TryGetValue(fullPath, out familyName))
            {
                return !string.IsNullOrWhiteSpace(familyName);
            }
        }

        try
        {
            if (FontManager.Current.SystemFonts is not FontCollectionBase systemFonts)
            {
                return false;
            }

            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (!systemFonts.TryAddGlyphTypeface(stream, out var glyphTypeface) || glyphTypeface == null)
            {
                return false;
            }

            familyName = !string.IsNullOrWhiteSpace(glyphTypeface.TypographicFamilyName)
                ? glyphTypeface.TypographicFamilyName
                : glyphTypeface.FamilyName;
            if (string.IsNullOrWhiteSpace(familyName))
            {
                return false;
            }

            lock (RegistryLock)
            {
                RegisteredFontPaths[fullPath] = familyName;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void UnregisterFontFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            string fullPath = Path.GetFullPath(filePath);
            lock (RegistryLock)
            {
                RegisteredFontPaths.Remove(fullPath);
            }
        }
        catch
        {
        }
    }

    public static void RegisterAllInstalledFonts(IReadOnlyList<CustomFontInfo>? preloadedFonts = null, string? fontsDirectory = null)
    {
        if (Application.Current == null) return;

        var fonts = preloadedFonts ?? CustomFontService.GetCustomFonts(fontsDirectory);
        foreach (var font in fonts)
        {
            foreach (string path in font.FilePaths.Where(File.Exists))
            {
                TryRegisterFontFile(path, out _);
            }
        }
    }
}
