using Microsoft.AspNetCore.Http;

namespace HookRelay.Api.Endpoints;

internal static class ProblemResults
{
    public static IResult BadRequest(string detail) =>
        Results.Problem(
            title: "Bad Request",
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest,
            type: "https://tools.ietf.org/html/rfc9110#section-15.5.1");

    public static IResult Unauthorized(string detail) =>
        Results.Problem(
            title: "Unauthorized",
            detail: detail,
            statusCode: StatusCodes.Status401Unauthorized,
            type: "https://tools.ietf.org/html/rfc9110#section-15.5.2");

    public static IResult Forbidden(string detail) =>
        Results.Problem(
            title: "Forbidden",
            detail: detail,
            statusCode: StatusCodes.Status403Forbidden,
            type: "https://tools.ietf.org/html/rfc9110#section-15.5.4");

    public static IResult NotFound(string detail) =>
        Results.Problem(
            title: "Not Found",
            detail: detail,
            statusCode: StatusCodes.Status404NotFound,
            type: "https://tools.ietf.org/html/rfc9110#section-15.5.5");

    public static IResult Conflict(string detail) =>
        Results.Problem(
            title: "Conflict",
            detail: detail,
            statusCode: StatusCodes.Status409Conflict,
            type: "https://tools.ietf.org/html/rfc9110#section-15.5.10");

    public static IResult PayloadTooLarge(string detail) =>
        Results.Problem(
            title: "Payload Too Large",
            detail: detail,
            statusCode: StatusCodes.Status413PayloadTooLarge,
            type: "https://tools.ietf.org/html/rfc9110#section-15.5.14");

    public static IResult UnsupportedMediaType(string detail) =>
        Results.Problem(
            title: "Unsupported Media Type",
            detail: detail,
            statusCode: StatusCodes.Status415UnsupportedMediaType,
            type: "https://tools.ietf.org/html/rfc9110#section-15.5.16");

    public static IResult ValidationError(IReadOnlyDictionary<string, string[]> errors) =>
        Results.ValidationProblem(
            errors: errors,
            detail: "One or more validation errors occurred.",
            title: "Unprocessable Content",
            statusCode: StatusCodes.Status422UnprocessableEntity,
            type: "https://tools.ietf.org/html/rfc9110#section-15.5.21");
}

