using KiteConnectSample.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class LoginInputTests
{
    [DataTestMethod]
    [DataRow("SampleRequest123", "SampleRequest123")]
    [DataRow(" http://localhost/?action=login&status=success&request_token=SampleRequest123 ", "SampleRequest123")]
    [DataRow("https://example.test/callback?request_token=Sample%52equest123&status=success", "SampleRequest123")]
    public void AcceptsRawTokensAndRedirectUrls(string input, string expected) =>
        Assert.AreEqual(expected, KiteService.ExtractRequestToken(input));

    [DataTestMethod]
    [DataRow("")]
    [DataRow("http://localhost/?status=success")]
    [DataRow("http://localhost/?request_token=one&request_token=two")]
    [DataRow("http://localhost/?request_token=sample&status=error")]
    [DataRow("file:///tmp/?request_token=sample")]
    [DataRow("token with spaces")]
    public void RejectsMissingAmbiguousOrFailedLoginInput(string input) =>
        Assert.ThrowsException<ArgumentException>(() => KiteService.ExtractRequestToken(input));
}
