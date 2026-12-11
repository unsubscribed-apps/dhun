using VoxType.Core.Text;

namespace VoxType.Core.Tests;

public class TextShaperTests
{
    [Fact]
    public void Terminal_text_becomes_one_line_so_nothing_runs()
    {
        var shaped = TextShaper.ForInsertion("git status\r\nthen\n\n  push", singleLine: true, trailingSpace: false);
        Assert.Equal("git status then push", shaped);
        Assert.DoesNotContain('\n', shaped);
    }

    [Fact]
    public void Line_breaks_are_kept_outside_terminals()
    {
        Assert.Equal("Hi Sam,\nThanks!", TextShaper.ForInsertion("  Hi Sam,\nThanks!  ", singleLine: false, trailingSpace: false));
    }

    [Fact]
    public void Trailing_space_is_added_only_to_real_text()
    {
        Assert.Equal("Done. ", TextShaper.ForInsertion("Done.", singleLine: false, trailingSpace: true));
        Assert.Equal("", TextShaper.ForInsertion("   ", singleLine: false, trailingSpace: true));
    }
}
