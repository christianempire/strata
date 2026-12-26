using System.Net;
using Microsoft.AspNetCore.Http;

namespace Strata.Host.Api;

/// <summary>
/// Refuses requests that reached the loopback port under some other machine's name.
/// </summary>
/// <remarks>
/// Listening on loopback keeps other machines out, but not web pages open on this one. The browser's
/// same-origin rule is what stops a page reading this API, and it goes by name: a page on
/// <c>evil.example</c> that points its own name at 127.0.0.1 after loading is, to the browser, still
/// talking to itself. The request then arrives here saying <c>Host: evil.example</c>, and that is
/// what gives it away.
/// <para>
/// The Origin check covers the other direction. A page may send a request it is not allowed to read
/// the answer to, and starting a scan needs no answer.
/// </para>
/// </remarks>
internal static class LocalRequests
{
    internal static async Task Require(HttpContext context, RequestDelegate next)
    {
        if (IsLocal(context.Request.Host.Host, context.Request.Headers.Origin.ToString()))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;

        await context.Response
            .WriteAsJsonAsync(new ApiError("Strata only answers to localhost."))
            .ConfigureAwait(false);
    }

    /// <param name="host">The Host header without its port.</param>
    /// <param name="origin">The Origin header, empty when the browser sent none.</param>
    internal static bool IsLocal(string host, string origin)
        => IsLocalName(host)
           && (origin.Length == 0
               || (Uri.TryCreate(origin, UriKind.Absolute, out var from) && IsLocalName(from.Host)));

    private static bool IsLocalName(string name)
        => name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
           || (IPAddress.TryParse(name, out var address) && IPAddress.IsLoopback(address));
}
