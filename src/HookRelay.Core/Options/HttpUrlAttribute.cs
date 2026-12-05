using System.ComponentModel.DataAnnotations;

namespace HookRelay.Core.Options;

/// <summary>
/// Accepts only absolute http or https URLs. The built-in <c>[Url]</c> also lets through
/// schemes such as <c>ftp://</c>, which an OTLP exporter cannot use.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class HttpUrlAttribute : ValidationAttribute
{
    public HttpUrlAttribute()
        : base("The {0} field must be an absolute http or https URL.")
    {
    }

    public override bool IsValid(object? value)
    {
        // Null is left to [Required], following the DataAnnotations convention.
        if (value is null)
        {
            return true;
        }

        return value is string text
            && Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }
}

