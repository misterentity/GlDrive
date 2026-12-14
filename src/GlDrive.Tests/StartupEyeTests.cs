using System.Security.Cryptography;
using GlDrive.UI;
using Xunit;

namespace GlDrive.Tests;

public class StartupEyeTests
{
    [Theory]
    [InlineData(9,"9C73EA89EA0266759CD40AD68DC5CCFC4621AC4CBA813C2E2BC3502EC4EB6350")]
    [InlineData(35,"37080D23AB2A7E71098B048E8211BC7AED77BB0413066EE25F4E8D2F4CCE2D7E")]
    [InlineData(74,"BAF6015ED30ECFA9F7B238EBA5D7D9E710FB4F7C49F18226AB8B175882559F6B")]
    [InlineData(99,"FFCDABB6785C4CD8FDD11D2B3AB97D774E1FC404EF783A4927C6D5EFA72ECD7D")]
    public void MatchesGeneratedPixels(int frame,string expected)
    {
        var sequence=new EyeSequence();
        var buffer=new byte[EyeSequence.Height*EyeSequence.Stride];
        sequence.Draw(frame,buffer);
        Assert.Equal(expected,Convert.ToHexString(SHA256.HashData(buffer)));
        Assert.Throws<ArgumentOutOfRangeException>(()=>sequence.Draw(EyeSequence.Count,buffer));
    }
}
