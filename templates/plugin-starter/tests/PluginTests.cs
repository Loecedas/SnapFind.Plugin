using Xunit;

namespace __PLUGIN_ID__.Tests;

public sealed class PluginTests
{
    [Fact]
    public void Manifest_HasExpectedIdentity()
    {
        using var plugin = new __CLASS_NAME__();
        Assert.Equal("__PLUGIN_ID__", plugin.Manifest.Id);
        Assert.Equal(3, plugin.Manifest.ApiVersion);
    }
}
