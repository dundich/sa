using Sa.Media.Echo;
using Sa.Media.Echo.Core;

namespace Sa.MediaTests.Echo;

public sealed class LinearModeTests
{
    [Theory]
    [InlineData(EchoProcessingMode.Auto, 32_000_000, true)]
    [InlineData(EchoProcessingMode.Auto, 32_000_001, false)]
    [InlineData(EchoProcessingMode.MaximumSpeed, 100_000_000, true)]
    [InlineData(EchoProcessingMode.MaximumSpeed, 100_000_001, false)]
    [InlineData(EchoProcessingMode.MinimumMemory, 1, false)]
    [InlineData(EchoProcessingMode.MinimumMemoryFastNormalize, 1, false)]
    public void UseInMemory_RespectsStereoFrameLimits(EchoProcessingMode mode, long frames, bool expected)
        => Assert.Equal(expected, LinearMode.UseInMemory(mode, frames));
}
