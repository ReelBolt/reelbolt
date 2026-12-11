using Microsoft.Extensions.Configuration;

namespace ReelBolt.Shared.Workflows;

public static class VideoSourceLimitsConfiguration
{
    extension(VideoSourceLimits)
    {
        public static VideoSourceLimits From(IConfiguration configuration)
        {
            long bytes = configuration.GetValue<long?>($"{VideoSourceLimits.SectionName}:MaxBytes") ?? VideoSourceLimits.DefaultMaxBytes;
            int seconds = configuration.GetValue<int?>($"{VideoSourceLimits.SectionName}:MaxSeconds") ?? VideoSourceLimits.DefaultMaxSeconds;
            return new VideoSourceLimits(bytes > 0 ? bytes : VideoSourceLimits.DefaultMaxBytes, seconds > 0 ? seconds : VideoSourceLimits.DefaultMaxSeconds);
        }
    }
}
