using System.Globalization;
using System.Text;
using Usb3Video.AnalyticsTests;

Console.OutputEncoding = Encoding.UTF8;
Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;

var harness = new TestHarness();
FrameRateAnalyzerSuite.Run(harness);
SignalDetectorSuite.Run(harness);
NativeResolutionSuite.Run(harness);
PerformanceSuite.Run(harness);

Console.WriteLine();
if (harness.Failures.Count > 0)
{
    Console.WriteLine("Failures:");
    foreach (string failure in harness.Failures) Console.WriteLine(" - " + failure);
}

Console.WriteLine($"AnalyticsTests: {harness.Passed} passed, {harness.Failed} failed");
return harness.Failed == 0 ? 0 : 1;
