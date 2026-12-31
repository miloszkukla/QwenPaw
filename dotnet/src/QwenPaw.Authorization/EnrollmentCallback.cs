using System.Net;
using System.Text.Json.Serialization;
using System.Web;

namespace QwenPaw.Authorization;

/// <summary>One browser redirect for an enrollment flow that generates its own nonce and PKCE verifier.</summary>
public sealed record EnrollmentCallback([property: JsonIgnore] string Nonce, [property: JsonIgnore] string State,
    [property: JsonIgnore] string Code)
{
    public override string ToString() => "Local enrollment response";

    public static async Task<EnrollmentCallback> ReceiveAsync(Uri platform,
        Func<Uri, CancellationToken, Task<Uri>> begin, Func<Uri, CancellationToken, Task> openBrowser,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        using var listener = LoopbackCallback.Listen(IPAddress.Loopback, 0);
        var origin = new Uri("http://" + listener.LocalEndpoint);
        var login = await begin(origin, deadline.Token).ConfigureAwait(false);
        if (!login.IsAbsoluteUri || login.Scheme != "https" || login.UserInfo.Length != 0 ||
            login.GetLeftPart(UriPartial.Authority) != platform.GetLeftPart(UriPartial.Authority) ||
            login.Fragment.Length != 0)
            throw new OAuthException(OAuthFailure.Protocol);

        var fields = HttpUtility.ParseQueryString(login.Query);
        if (fields.GetValues("state") is not [{ Length: >= 20 and <= 256 } state] ||
            state.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) ||
            fields.GetValues("redirect_uri") is not [var redirect] ||
            !Uri.TryCreate(redirect, UriKind.Absolute, out var address) ||
            address.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority) ||
            address.OriginalString != address.AbsoluteUri || address.Query.Length != 0 || address.Fragment.Length != 0 ||
            address.Segments is not ["/", "callback/", { Length: >= 20 and <= 256 } nonce] ||
            nonce.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new OAuthException(OAuthFailure.Protocol);

        using var callback = new LoopbackCallback(listener, platform, address, state);
        var response = callback.WaitAsync(deadline.Token);
        try
        {
            await openBrowser(login, deadline.Token).ConfigureAwait(false);
            return new(nonce, state, await response.ConfigureAwait(false));
        }
        finally
        {
            await deadline.CancelAsync().ConfigureAwait(false);
            await ((Task)response).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
