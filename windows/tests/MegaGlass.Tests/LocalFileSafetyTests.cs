// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using Xunit;

namespace MegaGlass.Tests;

public class LocalFileSafetyTests
{
    [Fact]
    public void DisplayNameDropsDirectionMarksAndReplacesControls()
    {
        Assert.Equal("invoicefdp.exe", LocalFileSafety.DisplayName("invoice‮fdp.exe"));
        Assert.Equal("a�b", LocalFileSafety.DisplayName("a\nb"));
    }

    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("a:b?.txt", "a_b_.txt")]
    [InlineData("name. ", "name")]
    [InlineData("..", "Untitled")]
    public void FilenameFitsWindows(string name, string expected) => Assert.Equal(expected, LocalFileSafety.Filename(name));

    [Fact]
    public void LongNamesKeepTheirExtension()
    {
        string name = LocalFileSafety.Filename(new string('x', 300) + ".mp4");
        Assert.True(name.Length <= 240);
        Assert.EndsWith(".mp4", name);
    }
}
