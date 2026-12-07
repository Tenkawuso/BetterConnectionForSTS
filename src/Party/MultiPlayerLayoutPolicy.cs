using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterConnection.Party;

/// <summary>
/// Computed slot transform relative to an anchor container for an extra (5th-8th) RestSite seat.
/// </summary>
public readonly struct ExtraRestSiteSlot
{
    public ExtraRestSiteSlot(int slotIndex, float positionX, float positionY, float scale)
    {
        SlotIndex = slotIndex;
        PositionX = positionX;
        PositionY = positionY;
        Scale = scale;
    }

    public int SlotIndex { get; }
    public float PositionX { get; }
    public float PositionY { get; }
    public float Scale { get; }
}

/// <summary>
/// Computed 2D grid slot and controller focus neighbor indices for high-count treasure relic collections.
/// </summary>
public readonly struct TreasureRelicGridSlot
{
    public TreasureRelicGridSlot(
        int index,
        float centerX,
        float centerY,
        float scale,
        int leftIndex,
        int rightIndex,
        int upIndex,
        int downIndex)
    {
        Index = index;
        CenterX = centerX;
        CenterY = centerY;
        Scale = scale;
        LeftIndex = leftIndex;
        RightIndex = rightIndex;
        UpIndex = upIndex;
        DownIndex = downIndex;
    }

    public int Index { get; }
    public float CenterX { get; }
    public float CenterY { get; }
    public float Scale { get; }
    public int LeftIndex { get; }
    public int RightIndex { get; }
    public int UpIndex { get; }
    public int DownIndex { get; }
}

/// <summary>
/// Angular/positional stagger applied to a treasure-room player hand beyond the 4th seat.
/// </summary>
public readonly struct HandStagger
{
    public HandStagger(float angleOffsetRadians, float positionOffsetX, float positionOffsetY)
    {
        AngleOffsetRadians = angleOffsetRadians;
        PositionOffsetX = positionOffsetX;
        PositionOffsetY = positionOffsetY;
    }

    public float AngleOffsetRadians { get; }
    public float PositionOffsetX { get; }
    public float PositionOffsetY { get; }
}

/// <summary>
/// Pure deterministic layout policy for 5-8 player screens while keeping &lt;= 4 players identical to vanilla.
/// </summary>
public static class MultiPlayerLayoutPolicy
{
    public const int VanillaStandardCap = PartyCapacityPolicy.DefaultHostCapacity;

    public static bool RequiresExpandedRestSiteLayout(int playerCount) => playerCount > VanillaStandardCap;

    public static bool RequiresExpandedTreasureGrid(int relicCount, int existingLayoutCount) =>
        relicCount > Math.Max(0, existingLayoutCount);

    public static IReadOnlyList<ExtraRestSiteSlot> ComputeRestSiteExtraSlots(
        IReadOnlyList<(float X, float Y)> vanillaPositions,
        int totalPlayers)
    {
        if (vanillaPositions is null)
        {
            throw new ArgumentNullException(nameof(vanillaPositions));
        }

        if (totalPlayers <= vanillaPositions.Count || vanillaPositions.Count == 0)
        {
            return Array.Empty<ExtraRestSiteSlot>();
        }

        int extraCount = totalPlayers - vanillaPositions.Count;
        var slots = new ExtraRestSiteSlot[extraCount];

        // Derive bounds from the 4 vanilla Character_1..4 slots so back-row seats frame the fire symmetrically
        // across arbitrary resolutions and scene coordinates.
        float minX = vanillaPositions[0].X;
        float maxX = vanillaPositions[0].X;
        float minY = vanillaPositions[0].Y;
        float maxY = vanillaPositions[0].Y;
        for (int i = 1; i < vanillaPositions.Count; i++)
        {
            if (vanillaPositions[i].X < minX) minX = vanillaPositions[i].X;
            if (vanillaPositions[i].X > maxX) maxX = vanillaPositions[i].X;
            if (vanillaPositions[i].Y < minY) minY = vanillaPositions[i].Y;
            if (vanillaPositions[i].Y > maxY) maxY = vanillaPositions[i].Y;
        }

        float centerX = (minX + maxX) * 0.5f;
        float spanX = Math.Max(220f, maxX - minX);
        float spanY = Math.Max(80f, maxY - minY);
        float backRowY = minY - Math.Clamp(spanY * 0.65f, 55f, 120f);
        float outerSpan = spanX * 1.12f;

        for (int i = 0; i < extraCount; i++)
        {
            float normalized = extraCount == 1
                ? 0f
                : ((float)i / (extraCount - 1)) * 2f - 1f; // -1..+1
            // Slight concave arc higher on outer seats so center fire stays unobstructed.
            float arcLift = Math.Abs(normalized) * 18f;
            float x = centerX + normalized * (outerSpan * 0.5f);
            float y = backRowY - arcLift;
            slots[i] = new ExtraRestSiteSlot(vanillaPositions.Count + i, x, y, 0.85f);
        }

        return slots;
    }

    public static IReadOnlyList<TreasureRelicGridSlot> ComputeTreasureRelicGrid(
        int relicCount,
        float holderWidth = 140f,
        float holderHeight = 140f)
    {
        if (relicCount <= 0)
        {
            return Array.Empty<TreasureRelicGridSlot>();
        }

        int rows = relicCount <= 4 ? 1 : (relicCount <= 12 ? 2 : 3);
        int cols = (int)Math.Ceiling((double)relicCount / rows);
        float scale = cols >= 5 ? 0.85f : (relicCount > 4 ? 0.92f : 1.0f);
        float gapX = holderWidth * scale * 1.28f;
        float gapY = holderHeight * scale * 1.32f;

        var positions = new (float X, float Y)[relicCount];
        for (int index = 0; index < relicCount; index++)
        {
            int row = index / cols;
            int col = index % cols;
            int itemsInRow = Math.Min(cols, relicCount - row * cols);
            positions[index] = (
                (col - (itemsInRow - 1) * 0.5f) * gapX,
                (row - (rows - 1) * 0.5f) * gapY);
        }

        var neighbors = ComputePositionBasedGridNeighbors(positions, Math.Max(20f, gapY * 0.45f));
        var slots = new TreasureRelicGridSlot[relicCount];
        for (int i = 0; i < relicCount; i++)
        {
            var n = neighbors[i];
            slots[i] = new TreasureRelicGridSlot(
                i,
                n.CenterX,
                n.CenterY,
                scale,
                n.LeftIndex,
                n.RightIndex,
                n.UpIndex,
                n.DownIndex);
        }

        return slots;
    }

    /// <summary>
    /// Computes 2D controller focus links from actual live holder coordinates so Round 2+ navigation
    /// remains accurate after arbitrary holders are claimed and removed.
    /// </summary>
    public static IReadOnlyList<TreasureRelicGridSlot> ComputePositionBasedGridNeighbors(
        IReadOnlyList<(float X, float Y)> positions,
        float rowTolerance = 45f)
    {
        if (positions is null)
        {
            throw new ArgumentNullException(nameof(positions));
        }

        if (positions.Count == 0)
        {
            return Array.Empty<TreasureRelicGridSlot>();
        }

        var orderByY = Enumerable.Range(0, positions.Count)
            .OrderBy(i => positions[i].Y)
            .ThenBy(i => positions[i].X)
            .ToList();

        var visualRows = new List<List<int>>();
        var rowSumY = new List<float>();
        foreach (int idx in orderByY)
        {
            float y = positions[idx].Y;
            if (visualRows.Count == 0 ||
                Math.Abs(y - (rowSumY[visualRows.Count - 1] / visualRows[visualRows.Count - 1].Count)) > rowTolerance)
            {
                visualRows.Add(new List<int> { idx });
                rowSumY.Add(y);
            }
            else
            {
                int r = visualRows.Count - 1;
                visualRows[r].Add(idx);
                rowSumY[r] += y;
            }
        }

        for (int r = 0; r < visualRows.Count; r++)
        {
            visualRows[r].Sort((a, b) =>
            {
                int cmp = positions[a].X.CompareTo(positions[b].X);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
        }

        var slots = new TreasureRelicGridSlot[positions.Count];
        for (int r = 0; r < visualRows.Count; r++)
        {
            List<int> row = visualRows[r];
            for (int c = 0; c < row.Count; c++)
            {
                int index = row[c];
                int left = row[(c - 1 + row.Count) % row.Count];
                int right = row[(c + 1) % row.Count];
                int up = index;
                int down = index;

                if (visualRows.Count > 1)
                {
                    List<int> prevRow = visualRows[(r - 1 + visualRows.Count) % visualRows.Count];
                    List<int> nextRow = visualRows[(r + 1) % visualRows.Count];
                    up = FindNearestByX(positions, positions[index].X, prevRow);
                    down = FindNearestByX(positions, positions[index].X, nextRow);
                }

                slots[index] = new TreasureRelicGridSlot(
                    index,
                    positions[index].X,
                    positions[index].Y,
                    1.0f,
                    left,
                    right,
                    up,
                    down);
            }
        }

        return slots;
    }

    private static int FindNearestByX(IReadOnlyList<(float X, float Y)> positions, float targetX, IReadOnlyList<int> row)
    {
        int best = row[0];
        float bestDx = Math.Abs(positions[best].X - targetX);
        for (int i = 1; i < row.Count; i++)
        {
            int candidate = row[i];
            float dx = Math.Abs(positions[candidate].X - targetX);
            if (dx < bestDx)
            {
                bestDx = dx;
                best = candidate;
            }
        }

        return best;
    }

    public static HandStagger ComputeHandStagger(int handIndex, int totalPlayers)
    {
        if (totalPlayers <= VanillaStandardCap || handIndex < VanillaStandardCap)
        {
            return new HandStagger(0f, 0f, 0f);
        }

        // Offset seats 4..7 diagonally from seats 0..3 around the chest edges.
        int cardinal = handIndex % 4;
        float angleDelta = 0.34f;
        return cardinal switch
        {
            0 => new HandStagger(angleDelta, 56f, 0f),
            1 => new HandStagger(angleDelta, 0f, -48f),
            2 => new HandStagger(-angleDelta, 0f, 48f),
            _ => new HandStagger(-angleDelta, -56f, 0f)
        };
    }

    public static float ComputeCompactListScale(
        int itemCount,
        float estimatedItemHeight,
        float availableHeight,
        int vanillaMaxCount = VanillaStandardCap,
        float minScale = 0.50f)
    {
        if (itemCount <= vanillaMaxCount || estimatedItemHeight <= 0f || availableHeight <= 0f)
        {
            return 1.0f;
        }

        float desiredTotal = itemCount * estimatedItemHeight;
        if (desiredTotal <= availableHeight)
        {
            return 1.0f;
        }

        return Math.Clamp(availableHeight / desiredTotal, minScale, 0.90f);
    }
}
