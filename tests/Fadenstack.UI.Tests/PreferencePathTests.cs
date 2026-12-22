using Fadenstack.Storage;
using Fadenstack.UI.Services;
using Xunit;

namespace Fadenstack.UI.Tests;

public class PreferencePathTests
{
    /// <summary>
    /// The preferences lie directly in the settings root: on Windows the roaming folder (<c>StorageTests</c> checks the roots). This
    /// assembly's roots point at a temporary folder (<c>TestRoot</c>), so the real roaming folder is never asked here.
    /// </summary>
    [Fact]
    public void The_preferences_stay_in_the_settings_root()
    {
        Assert.Equal(Path.Combine(FadenstackPaths.SettingsRoot, "preferences.json"), FilePreferenceStore.DefaultPath);
    }
}
