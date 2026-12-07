namespace HookRelay.Core.Delivery;

public interface IRandomSource
{
    /// <summary>
    /// Returns a random floating-point number in the range [0.0, 1.0).
    /// </summary>
    double NextDouble();
}

