using Homebase.SignupGuard;

namespace Raven.Hosting;

/// <param name="Ip">The visitor's address, as the identity host saw it; this service only sees the host's</param>
/// <param name="Server">The identity host's provisioning domain</param>
public record GuardCheckRequest(string? Ip, string? Server);

public record GuardPassRequest(string? Domain, string? Ip, string? Server, bool OwnDomain = false, string? PassId = null,
    string? CookieId = null, string? Email = null, string? InvitationCode = null);

public record GuardUseRequest(string? PassId, string? Domain);

public record GuardUndoUseRequest(string? PassId);

/// <param name="Answer">pass, busy or later</param>
public record GuardAnswerResponse(string Answer, string? PassId = null, long? ExpiresAt = null);

public record GuardValidateResponse(bool Valid);

public record GuardUseResponse(bool Used);

/// <summary>
/// The sign-up guard's API for the identity hosts, with the signup key (README, "Sign-up guard")
/// </summary>
internal static class SignupGuardApi
{
    public const string Root = "/api/v1/signup-guard";

    public static void Map(WebApplication app, ApiKey signupKey)
    {
        // Not held to the requests a minute each address gets: every visitor comes from their identity host's address,
        // so one busy visitor would stop everyone's sign-ups there
        var guardApi = app.MapGroup(Root)
            .AddEndpointFilter(BadRequestOnInvalid)
            .WithMetadata(signupKey)
            .DisableRateLimiting();

        guardApi.MapPost("/check", async (GuardCheckRequest request, SignupGuardService guard) =>
            new GuardAnswerResponse(Text(await guard.CheckAsync(request.Ip ?? "", request.Server ?? ""))));

        guardApi.MapPost("/request", async (GuardPassRequest request, SignupGuardService guard) =>
        {
            var result = await guard.RequestAsync(new SignupRequest(request.Domain ?? "", request.Ip ?? "",
                request.Server ?? "", request.OwnDomain, request.PassId, request.CookieId, request.Email,
                request.InvitationCode));
            return new GuardAnswerResponse(Text(result.Answer), result.PassId, result.ExpiresAt);
        });

        guardApi.MapPost("/validate", async (GuardUseRequest request, SignupGuardService guard) =>
            new GuardValidateResponse(await guard.ValidateAsync(request.PassId, request.Domain ?? "")));

        guardApi.MapPost("/use", async (GuardUseRequest request, SignupGuardService guard) =>
            new GuardUseResponse(await guard.UseAsync(request.PassId, request.Domain ?? "")));

        guardApi.MapPost("/undo-use", async (GuardUndoUseRequest request, SignupGuardService guard) =>
        {
            await guard.UndoUseAsync(request.PassId);
            return Results.NoContent();
        });
    }

    private static string Text(GuardAnswer answer) => answer switch
    {
        GuardAnswer.Pass => "pass",
        GuardAnswer.Busy => "busy",
        _ => "later",
    };

    private static async ValueTask<object?> BadRequestOnInvalid(EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (InvalidGuardInputException e)
        {
            return Results.BadRequest(e.Message);
        }
    }
}
