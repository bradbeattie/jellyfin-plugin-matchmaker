using Jellyfin.Plugin.Matchmaker.Scoring;
using Xunit;

namespace Jellyfin.Plugin.Matchmaker.Tests;

public class LanguageTests
{
    [Theory]
    [InlineData("ko", "ko")]
    [InlineData(" KO ", "ko")]
    [InlineData("Korean", "ko")]
    [InlineData("english", "en")]
    [InlineData("cn", "cn")]
    [InlineData("Cantonese", "cn")]
    [InlineData("Klingon", "klingon")]
    public void CodesAndNamesBecomeOneKey(string value, string key)
        => Assert.Equal(key, Languages.Key(value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("xx")]
    [InlineData("zxx")]
    public void NoLanguageIsNoKey(string? value)
        => Assert.Null(Languages.Key(value));

    [Theory]
    [InlineData("ko", "Korean")]
    [InlineData("cn", "Cantonese")]
    [InlineData("klingon", "klingon")]
    public void KeysHaveReadableNames(string key, string name)
        => Assert.Equal(name, Languages.DisplayName(key));
}
