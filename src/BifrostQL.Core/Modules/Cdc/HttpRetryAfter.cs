using System;
using System.Net.Http;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>The one reader of an HTTP answer's <c>Retry-After</c> header for the CDC sinks.</summary>
    internal static class HttpRetryAfter
    {
        /// <summary>The wait asked for, in seconds or as a date; null when absent or already past.</summary>
        public static TimeSpan? Of(HttpResponseMessage response)
        {
            var header = response.Headers.RetryAfter;
            var wait = header?.Delta ?? header?.Date - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : null;
        }
    }
}
