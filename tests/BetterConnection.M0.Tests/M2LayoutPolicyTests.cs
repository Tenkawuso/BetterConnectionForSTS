using System.Linq;
using BetterConnection.Party;
using Xunit;

namespace BetterConnection.M0.Tests;

public class M2LayoutPolicyTests
{
    private static readonly (float X, float Y)[] VanillaRestPositions =
    {
        (360f, 540f),
        (600f, 520f),
        (1320f, 520f),
        (1560f, 540f)
    };

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void RestSiteExtraSlotsRemainEmptyUpToVanillaCap(int totalPlayers)
    {
        Assert.False(MultiPlayerLayoutPolicy.RequiresExpandedRestSiteLayout(totalPlayers));
        Assert.Empty(MultiPlayerLayoutPolicy.ComputeRestSiteExtraSlots(VanillaRestPositions, totalPlayers));
    }

    [Theory]
    [InlineData(5, 1)]
    [InlineData(6, 2)]
    [InlineData(8, 4)]
    public void RestSiteExtraSlotsExpandCleanlyForFiveToEightPlayers(int totalPlayers, int expectedExtra)
    {
        Assert.True(MultiPlayerLayoutPolicy.RequiresExpandedRestSiteLayout(totalPlayers));
        var extra = MultiPlayerLayoutPolicy.ComputeRestSiteExtraSlots(VanillaRestPositions, totalPlayers);

        Assert.Equal(expectedExtra, extra.Count);
        for (int i = 0; i < extra.Count; i++)
        {
            Assert.Equal(4 + i, extra[i].SlotIndex);
            Assert.Equal(0.85f, extra[i].Scale);
            Assert.True(extra[i].PositionY < 520f);
        }

        Assert.Equal(extra.Count, extra.Select(s => s.PositionX).Distinct().Count());
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void TreasureGridSupportsEightAndTenRelicsWithTwoWayNavigation(int relicCount)
    {
        Assert.True(MultiPlayerLayoutPolicy.RequiresExpandedTreasureGrid(relicCount, existingLayoutCount: 6));
        Assert.False(MultiPlayerLayoutPolicy.RequiresExpandedTreasureGrid(4, existingLayoutCount: 6));

        var grid = MultiPlayerLayoutPolicy.ComputeTreasureRelicGrid(relicCount);
        Assert.Equal(relicCount, grid.Count);

        for (int i = 0; i < grid.Count; i++)
        {
            var slot = grid[i];
            Assert.Equal(i, slot.Index);
            Assert.InRange(slot.LeftIndex, 0, relicCount - 1);
            Assert.InRange(slot.RightIndex, 0, relicCount - 1);
            Assert.InRange(slot.UpIndex, 0, relicCount - 1);
            Assert.InRange(slot.DownIndex, 0, relicCount - 1);
            Assert.NotEqual(i, slot.UpIndex);
            Assert.NotEqual(i, slot.DownIndex);
        }

        // Distinct non-overlapping centers.
        Assert.Equal(relicCount, grid.Select(g => (g.CenterX, g.CenterY)).Distinct().Count());
    }

    [Fact]
    public void TreasureRoundTwoNavigationUsesActualSurvivingCoordinatesInTenRelicChest()
    {
        var roundOne = MultiPlayerLayoutPolicy.ComputeTreasureRelicGrid(10);

        // Award entire bottom row (indices 5..9), leaving 5 relics in the top row (indices 0..4).
        var topRowOnly = roundOne.Take(5).Select(s => (s.CenterX, s.CenterY)).ToArray();
        var roundTwoTop = MultiPlayerLayoutPolicy.ComputePositionBasedGridNeighbors(topRowOnly);
        Assert.Equal(5, roundTwoTop.Count);

        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(i, roundTwoTop[i].UpIndex);
            Assert.Equal(i, roundTwoTop[i].DownIndex);
            Assert.Equal((i + 1) % 5, roundTwoTop[i].RightIndex);
            Assert.Equal((i + 4) % 5, roundTwoTop[i].LeftIndex);
        }

        // Jagged Round 2 survival: top [0, 2, 4] (cols 0,2,4) and bottom [5, 7] (cols 0,2).
        int[] survivingIds = { 0, 2, 4, 5, 7 };
        var jaggedPositions = survivingIds.Select(id => (roundOne[id].CenterX, roundOne[id].CenterY)).ToArray();
        var roundTwoJagged = MultiPlayerLayoutPolicy.ComputePositionBasedGridNeighbors(jaggedPositions);

        // Top row links horizontally within [0, 1, 2]; bottom row links within [3, 4].
        Assert.Equal(1, roundTwoJagged[0].RightIndex);
        Assert.Equal(2, roundTwoJagged[1].RightIndex);
        Assert.Equal(0, roundTwoJagged[2].RightIndex);
        Assert.Equal(4, roundTwoJagged[3].RightIndex);
        Assert.Equal(3, roundTwoJagged[4].RightIndex);

        // Vertical neighbors jump to closest X in the other surviving row.
        Assert.Equal(3, roundTwoJagged[0].DownIndex);
        Assert.Equal(4, roundTwoJagged[1].DownIndex);
        Assert.Equal(4, roundTwoJagged[2].DownIndex);
        Assert.Equal(0, roundTwoJagged[3].UpIndex);
        Assert.Equal(1, roundTwoJagged[4].UpIndex);
    }

    [Fact]
    public void HandStaggerLeavesFirstFourSeatsAndFourPlayerRunsUnchanged()
    {
        for (int idx = 0; idx < 4; idx++)
        {
            Assert.Equal(new HandStagger(0f, 0f, 0f), MultiPlayerLayoutPolicy.ComputeHandStagger(idx, totalPlayers: 4));
            Assert.Equal(new HandStagger(0f, 0f, 0f), MultiPlayerLayoutPolicy.ComputeHandStagger(idx, totalPlayers: 8));
        }

        var extraStaggers = Enumerable.Range(4, 4)
            .Select(i => MultiPlayerLayoutPolicy.ComputeHandStagger(i, totalPlayers: 8))
            .ToArray();

        Assert.All(extraStaggers, s => Assert.NotEqual(0f, s.AngleOffsetRadians));
        Assert.Equal(4, extraStaggers.Distinct().Count());
    }

    [Fact]
    public void CompactListScaleOnlyShrinksBeyondVanillaFourPlayers()
    {
        Assert.Equal(1.0f, MultiPlayerLayoutPolicy.ComputeCompactListScale(4, 76f, 260f));
        float eightScale = MultiPlayerLayoutPolicy.ComputeCompactListScale(8, 76f, 380f);
        Assert.InRange(eightScale, 0.50f, 0.90f);
    }
}
