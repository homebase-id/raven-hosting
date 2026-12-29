using System.Net;

namespace Homebase.SignupGuard.Tests;

public class NetworkListTests
{
    private static readonly NetworkList List = NetworkList.Read(new StringReader(
        "1.0.0.0\t1.0.0.255\t13335\tUS\tCLOUDFLARENET - Cloudflare, Inc.\n" +
        "1.0.1.0\t1.0.3.255\t0\tNone\tNot routed\n" +
        "1.0.4.0\t1.0.7.255\t38803\tAU\tGTELECOM\n" +
        "2a00:1::\t2a00:1:ffff:ffff:ffff:ffff:ffff:ffff\t64500\tDE\tSIX\n"));

    [TestCase("0.255.255.255", null)]
    [TestCase("1.0.0.0", 13335)]
    [TestCase("1.0.0.255", 13335)]
    [TestCase("1.0.1.0", null)]
    [TestCase("1.0.5.1", 38803)]
    [TestCase("1.0.8.0", null)]
    [TestCase("2a00:1:2::3", 64500)]
    [TestCase("2a00:2::", null)]
    public void AnAddressIsInItsRange(string ip, long? network) =>
        Assert.That(List.Find(IPAddress.Parse(ip)), Is.EqualTo(network));

    [Test]
    public void AnEmptyListKnowsNobody() =>
        Assert.That(NetworkList.Read(new StringReader("")).Find(IPAddress.Loopback), Is.Null);

    [Test]
    public void AFileThatIsNotAListIsRefused() =>
        Assert.Throws<FormatException>(() => NetworkList.Read(new StringReader("<html>Not found</html>")));
}
