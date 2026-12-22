using System.Globalization;

namespace Usb3Video.AnalyticsTests;

internal sealed class TestHarness
{
    public int Passed { get; private set; }
    public int Failed { get; private set; }
    public List<string> Failures { get; } = new();

    public void Section(string name) => Console.WriteLine("== " + name + " ==");
    public void Info(string message) => Console.WriteLine(message);

    public bool Check(bool condition, string name, string? detail = null)
    {
        if (condition)
        {
            Passed++;
            return true;
        }

        Failed++;
        var message = detail is null ? name : name + " — " + detail;
        Failures.Add(message);
        Console.WriteLine("FAIL: " + message);
        return false;
    }

    public void Equal<T>(T actual, T expected, string name)
    {
        if (EqualityComparer<T>.Default.Equals(actual, expected))
        {
            Passed++;
            return;
        }

        Check(false, name, $"expected {Format(expected)}, got {Format(actual)}");
    }

    public void Near(double actual, double expected, double tolerance, string name)
    {
        if (double.IsFinite(actual) && Math.Abs(actual - expected) <= tolerance)
        {
            Passed++;
            return;
        }

        Check(false, name,
            $"expected {expected.ToString("0.####", CultureInfo.InvariantCulture)} ±{tolerance.ToString("0.####", CultureInfo.InvariantCulture)}, " +
            $"got {actual.ToString("0.####", CultureInfo.InvariantCulture)}");
    }

    public void InRange(double actual, double min, double max, string name)
    {
        if (double.IsFinite(actual) && actual >= min && actual <= max)
        {
            Passed++;
            return;
        }

        Check(false, name,
            $"expected [{min.ToString("0.####", CultureInfo.InvariantCulture)}, {max.ToString("0.####", CultureInfo.InvariantCulture)}], " +
            $"got {actual.ToString("0.####", CultureInfo.InvariantCulture)}");
    }

    private static string Format<T>(T value) => value switch
    {
        null => "null",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture) ?? "",
        _ => value.ToString() ?? "",
    };
}
