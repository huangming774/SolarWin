namespace SolarWin.Helpers;

/// <summary>Estimate a short lookahead in rows from sampled scroll speed and visible density.</summary>
internal sealed class ScrollPrediction
{
    private long _lastTime;
    private double _offset;
    private int _edge = -1;
    private int _direction;

    public void Reset(double offset, long now)
    {
        _lastTime = now;
        _offset = offset;
        _edge = -1;
        _direction = 0;
    }

    public (int Step, int Rows, bool Cancel) Sample(double offset, double viewport,
        int first, int last, long now)
    {
        var elapsed = now - _lastTime;
        var delta = offset - _offset;
        if (viewport <= 0 || first < 0 || last < first || elapsed < 48 || Math.Abs(delta) < 16)
            return default;

        _lastTime = now;
        _offset = offset;
        var distance = Math.Abs(delta);
        // A jump (including history anchoring) tells us nothing about the next scroll.
        if (distance > viewport * 1.5)
        {
            Reset(offset, now);
            return (0, 0, true);
        }
        var direction = Math.Sign(delta);
        var edge = direction > 0 ? last : first;
        var reverse = _direction != 0 && direction != _direction;
        if (!reverse && _edge == edge) return default;
        _edge = edge;
        _direction = direction;
        // Edge rows are usually partial. When cards are tall, warming one more
        // card is sufficient and avoids competing with the visible images.
        var screens = Math.Clamp(distance * 190 / (Math.Min(elapsed, 180) * viewport), 0.35, 1.5);
        var count = last - first <= 2 ? 1
            : Math.Clamp((int)Math.Ceiling(screens * (last - first)), 1, 16);
        return (direction, count, reverse);
    }
}
