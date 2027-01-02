namespace Compression.Tests.Firmware;

/// <summary>When <see cref="BinwalkOracle"/> asks again, and when the first answer stands.</summary>
[TestFixture]
public class BinwalkOracleTests {

  private const string Lost = "\nAnalyzed 0 files for 85 file signatures (187 magic patterns) in 5.0 milliseconds\n";
  private const string NotRecognised = "\nAnalyzed 1 file for 85 file signatures (187 magic patterns) in 2.0 milliseconds\n";
  private const string Recognised = "0  0x0  TRX firmware image, version 1\n" + NotRecognised;

  private static (string? Answer, int Runs) Ask(params (int ExitCode, string StdOut, string StdErr)[] runs) {
    var count = 0;
    string? answer = null;
    try {
      answer = BinwalkOracle.FirstAnswer(() => runs[Math.Min(count++, runs.Length - 1)]);
    } catch (InvalidOperationException) {
      // no answer
    }
    return (answer, count);
  }

  [Test, Category("HappyPath")]
  public void GivenAScanThatLostItsResult_WhenAsked_ThenTheNextAnswerCounts()
    => Assert.That(Ask((0, Lost, ""), (0, Lost, ""), (0, Recognised, "")), Is.EqualTo((Recognised, 3)));

  [Test, Category("EdgeCase")]
  public void GivenAScanThatLostItsResultAndPanicked_WhenAsked_ThenTheNextAnswerCounts()
    => Assert.That(Ask((255, Lost, "SendError"), (0, Recognised, "")), Is.EqualTo((Recognised, 2)));

  [Test, Category("EdgeCase")]
  public void GivenAnImageBinwalkDoesNotRecognise_WhenAsked_ThenThatVerdictStandsAtOnce()
    => Assert.That(Ask((0, NotRecognised, ""), (0, Recognised, "")), Is.EqualTo((NotRecognised, 1)));

  [Test, Category("ErrorHandling")]
  public void GivenAFailedRun_WhenAsked_ThenItIsNotRepeated()
    => Assert.That(Ask((1, "", "no such file"), (0, Recognised, "")), Is.EqualTo(((string?)null, 1)));

  [Test, Category("ErrorHandling")]
  public void GivenScansThatAllLoseTheirResult_WhenAsked_ThenItGivesUp()
    => Assert.That(Ask((0, Lost, "")), Is.EqualTo(((string?)null, BinwalkOracle.MaxRuns)));
}
