using BetterLyrics.Core.Helpers.Lyrics;

namespace BetterLyrics.Core.Tests.Helpers;

[TestClass]
public class CreditLinesTests
{
    [TestMethod]
    public void Credit_lines_are_detected()
    {
        Assert.IsTrue(CreditLines.IsCreditLine("作词 : Derek A.E. Fuhrmann/Todd Clark"));
        Assert.IsTrue(CreditLines.IsCreditLine("作曲：Derek A.E. Fuhrmann"));
        Assert.IsTrue(CreditLines.IsCreditLine("Composer: Someone"));
        Assert.IsTrue(CreditLines.IsCreditLine("작사 : 아이유"));
    }

    [TestMethod]
    public void Lyrics_are_kept()
    {
        Assert.IsFalse(CreditLines.IsCreditLine("All my wolves begin to howl"));
        Assert.IsFalse(CreditLines.IsCreditLine("Oh there's a revolution coming"));
        Assert.IsFalse(CreditLines.IsCreditLine("Lyrics in my head: tonight")); // "Lyrics" not followed by a colon right away
        Assert.IsFalse(CreditLines.IsCreditLine(""));
    }
}
