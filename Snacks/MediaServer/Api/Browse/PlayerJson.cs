using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using Snacks.Json;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Events;

namespace Snacks.MediaServer.Api.Browse;

/// <summary>
///     JSON output of the browse, state and history routes: camelCase, compact, every member written
///     (nulls included — the contract's shapes list <c>parent: null</c>, <c>leafCount: null</c> …), times as UTC ISO-8601
///     with <c>Z</c>, dates (<c>releaseDate</c>) as <c>yyyy-MM-dd</c>. Independent of the host's MVC options, so the
///     production host (indented output) and the test host serialize identically, and large pages stay small.
/// </summary>
public static class PlayerJson
{
    /// <summary> The serializer options. </summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        // application/json responses are never embedded in HTML: write titles in other scripts as UTF-8, not \uXXXX.
        Encoder       = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters    = { new UtcDateTimeConverter(), new NullableUtcDateTimeConverter() },
        // A /home title's evidence is written once per response (HomeItemView.EvidenceFrom).
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver { Modifiers = { HomeItemView.OmitRepeatedEvidence } },
    };

    /// <summary> <c>200</c> with <paramref name="value"/> serialized by its runtime type. </summary>
    /// <param name="value"> The body. </param>
    public static IActionResult Ok(object value) => new JsonResult(value, Options);

    /// <summary>
    ///     <c>200</c> with <paramref name="value"/> and <paramref name="etag"/> (<c>Cache-Control: private, no-cache</c>, so
    ///     clients revalidate with <c>If-None-Match</c>).
    /// </summary>
    /// <param name="response"> The response (headers). </param>
    /// <param name="value"> The body. </param>
    /// <param name="etag"> The weak entity tag. </param>
    public static IActionResult Ok(HttpResponse response, object value, string etag)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.Headers.ETag         = etag;
        response.Headers.CacheControl = "private, no-cache";
        return new JsonResult(value, Options);
    }

    /// <summary> <c>304 Not Modified</c> with no body, repeating <paramref name="etag"/>. </summary>
    /// <param name="response"> The response (headers). </param>
    /// <param name="etag"> The current entity tag. </param>
    public static IActionResult NotModified(HttpResponse response, string etag)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.Headers.ETag         = etag;
        response.Headers.CacheControl = "private, no-cache";
        return new StatusCodeResult(StatusCodes.Status304NotModified);
    }

    /// <summary> Whether the request's <c>If-None-Match</c> names <paramref name="etag"/> (weak comparison; <c>*</c> is ignored). </summary>
    /// <param name="request"> The request. </param>
    /// <param name="etag"> The current entity tag (<c>W/"…"</c>). </param>
    public static bool Matches(HttpRequest request, string etag)
    {
        ArgumentNullException.ThrowIfNull(request);
        StringValues header = request.Headers.IfNoneMatch;
        if (StringValues.IsNullOrEmpty(header)) return false;
        var opaque = Opaque(etag);
        foreach (var value in header)
        {
            if (value == null) continue;
            foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                // "*" is ignored: it means "any current representation exists" (RFC 9110), which these routes only know
                // after the visibility and library checks — so it never short-circuits to 304 (players never send it).
                if (part != "*" && string.Equals(Opaque(part), opaque, StringComparison.Ordinal)) return true;
            }
        }
        return false;
    }

    private static string Opaque(string tag) => tag.StartsWith("W/", StringComparison.Ordinal) ? tag[2..] : tag;
}

/// <summary>
///     Weak ETags of <c>/home</c>, <c>/items</c>, <c>/items/index</c> and <c>/items/{id}</c>, computed
///     <b>without</b> running the list query: from the catalog revision (<see cref="CatalogRevision"/>), the profile's
///     state revision (<see cref="UserStateNotifier"/>), the profile, its <c>Version</c> and policy key, the route and its
///     normalized query (plus, for <c>/home</c>, the six-hour featured bucket). Equal inputs mean an unchanged body, so a
///     matching <c>If-None-Match</c> answers <c>304</c> before any database work.
/// </summary>
public sealed class BrowseETags
{
    private readonly CatalogRevision   _catalog;
    private readonly UserStateNotifier _states;

    /// <summary> Creates the service. </summary>
    /// <param name="catalog"> The catalog revision. </param>
    /// <param name="states"> Per-profile state revisions. </param>
    public BrowseETags(CatalogRevision catalog, UserStateNotifier states)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(states);
        _catalog = catalog;
        _states  = states;
    }

    /// <summary> The weak ETag of <paramref name="scope"/> with <paramref name="query"/> for <paramref name="principal"/>. </summary>
    /// <param name="principal"> The profile. </param>
    /// <param name="scope"> The route (<c>home</c>, <c>items</c>, <c>items/index</c>, <c>items/42</c>). </param>
    /// <param name="query"> The normalized query (canonical form of the parsed filters). </param>
    public string For(PlayerPrincipal principal, string scope, string query)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var text = string.Join('\n',
            "v1",
            _catalog.Epoch, _catalog.Value,
            _states.Epoch, _states.RevisionOf(principal.UserId),
            principal.UserId, principal.UserVersion, principal.Policy?.Key ?? "-",
            scope, query);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return "W/\"" + Convert.ToBase64String(hash, 0, 18).Replace('+', '-').Replace('/', '_') + "\"";
    }
}
