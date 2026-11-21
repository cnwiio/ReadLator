using System;
using System.IO;
using System.Runtime.CompilerServices;
using NovelTranslator.Core.Settings;

namespace NovelTranslator.Tests;

internal static class TestSettingsIsolation
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        AppSettings.SettingsFilePathOverride = Path.Combine(
            Path.GetTempPath(),
            $"noveltranslator_test_settings_{Environment.ProcessId}.json");
    }
}
