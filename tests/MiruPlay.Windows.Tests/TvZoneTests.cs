using MiruPlay.Windows.Tv;

namespace MiruPlay.Windows.Tests;

public sealed class TvZoneTests
{
    private static void OnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { action(); } catch (Exception error) { failure = error; } });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (failure is not null) throw new AggregateException(failure);
    }

    private static TvZone Zone(TvZoneKind kind, int count, int columns = 1) =>
        new("z", kind, Enumerable.Range(0, count).Select(_ => new System.Windows.Controls.Button()).ToArray(), columns);

    [Fact]
    public void HorizontalZoneClampsAtBothEnds() => OnSta(() =>
    {
        var zone = Zone(TvZoneKind.Horizontal, 3);
        Assert.True(zone.TryMove(TvInputAction.Right, 0, out var next));
        Assert.Equal(1, next);
        Assert.True(zone.TryMove(TvInputAction.Right, 1, out next));
        Assert.Equal(2, next);
        Assert.False(zone.TryMove(TvInputAction.Right, 2, out _));
        Assert.False(zone.TryMove(TvInputAction.Left, 0, out _));
        Assert.False(zone.TryMove(TvInputAction.Up, 1, out _));
    });

    [Fact]
    public void GridZoneMovesRowMajorAndStopsAtEdges() => OnSta(() =>
    {
        var zone = Zone(TvZoneKind.Grid, 6, columns: 3);
        Assert.True(zone.TryMove(TvInputAction.Right, 0, out var next));
        Assert.Equal(1, next);
        Assert.True(zone.TryMove(TvInputAction.Right, 2, out next));
        Assert.Equal(3, next); // wraps to the next row
        Assert.True(zone.TryMove(TvInputAction.Down, 0, out next));
        Assert.Equal(3, next);
        Assert.True(zone.TryMove(TvInputAction.Up, 4, out next));
        Assert.Equal(1, next);
        Assert.False(zone.TryMove(TvInputAction.Up, 1, out _));
        Assert.False(zone.TryMove(TvInputAction.Down, 4, out _));
        Assert.False(zone.TryMove(TvInputAction.Left, 3, out _));
    });

    [Fact]
    public void GridZoneDownOnLastRowClampsToLastItem() => OnSta(() =>
    {
        var zone = Zone(TvZoneKind.Grid, 5, columns: 3); // last row has two items
        Assert.True(zone.TryMove(TvInputAction.Down, 1, out var next));
        Assert.Equal(4, next);
        Assert.False(zone.TryMove(TvInputAction.Down, 3, out _));
    });

    [Fact]
    public void EmptyZoneNeverMoves() => OnSta(() =>
    {
        var zone = Zone(TvZoneKind.Horizontal, 0);
        Assert.False(zone.TryMove(TvInputAction.Right, 0, out _));
    });

    [Fact]
    public void HorizontalZoneSkipsDisabledItemsInBothDirections() => OnSta(() =>
    {
        var items = Enumerable.Range(0, 5).Select(_ => new System.Windows.Controls.Button()).ToArray();
        items[1].IsEnabled = false; items[2].IsEnabled = false;
        var zone = new TvZone("z", TvZoneKind.Horizontal, items);
        Assert.True(zone.TryMove(TvInputAction.Right, 0, out var next));
        Assert.Equal(3, next);
        Assert.True(zone.TryMove(TvInputAction.Left, 3, out next));
        Assert.Equal(0, next);
        Assert.True(zone.TryMove(TvInputAction.Right, 3, out next));
        Assert.Equal(4, next);
        Assert.False(zone.TryMove(TvInputAction.Right, 4, out _));
    });
}
