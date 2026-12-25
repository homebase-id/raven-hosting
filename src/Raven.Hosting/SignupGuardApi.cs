using Homebase.SignupGuard;

namespace Raven.Hosting;

/// <param name="Ip">The visitor's address, as the identity host saw it; this service only sees the host's</param>
/// <param name="Server">The identity host's provisioning domain</param>
/// <param name="PassId">The pass the visitor already has, if any</param>
public record GuardCheckRequest(string? Ip, string? Server, string? PassId = null);

public record GuardPassRequest(string? Domain, string? Ip, string? Server, bool OwnDomain = false, string? PassId = null,
    string? CookieId = null, string? Email = null, string? InvitationCode = null);

/// <param name="Server">The identity host's provisioning domain: a pass is good only where it was given</param>
/// <param name="WithoutCode">Only for /use: no invitation code says what plan they get, so they start on the free one</param>
public record GuardUseRequest(string? PassId, string? Domain, string? Server, bool WithoutCode = false);

/// <param name="Answer">pass, busy or later</param>
public record GuardAnswerResponse(string Answer, string? PassId = null, long? ExpiresAt = null);

/// <param name="Answer">pass, busy or later</param>
/// <param name="CodeRequired">Whether signing up on that server takes an invitation code, so its page asks once</param>
public record GuardCheckResponse(string Answer, bool CodeRequired);

public record GuardValidateResponse(bool Valid);

/// <param name="Plan">The plan they start on, for the host to store on the new identity; null when their code says</param>
public record GuardUseResponse(bool Used, GuardStartPlan? Plan = null);

public record GuardStartPlan(string PlanId, long QuotaBytes, bool PublicWebPresence);

public record GuardCodeRequest(string? Server);

public record GuardCodeResponse(bool Required);

/// <summary>
/// The sign-up guard's API for the identity hosts, with the signup key (README, "Sign-up guard")
/// </summary>
internal static class SignupGuardApi
{
    public const string Root = "/api/v1/signup-guard";

    public static void Map(WebApplication app, ApiKey signupKey)
    {
        var guardApi = app.MapGroup(Root)
            .AddEndpointFilter(InvitationCodeApi.BadRequestOnInvalid)
            .WithMetadata(signupKey);

        guardApi.MapPost("/check", async (GuardCheckRequest request, SignupGuardService guard) =>
            new GuardCheckResponse(
                Text(await guard.CheckAsync(request.Ip, request.Server, request.PassId)),
                await guard.IsCodeRequiredAsync(request.Server)));

        guardApi.MapPost("/request", async (GuardPassRequest request, SignupGuardService guard, CancellationToken stopped) =>
        {
            var result = await guard.RequestAsync(new SignupRequest(request.Domain ?? "", request.Ip ?? "",
                request.Server ?? "", request.OwnDomain, request.PassId, request.CookieId, request.Email,
                request.InvitationCode), stopped);
            return new GuardAnswerResponse(Text(result.Answer), result.PassId, result.ExpiresAt);
        });

        guardApi.MapPost("/validate", async (GuardUseRequest request, SignupGuardService guard) =>
            new GuardValidateResponse(await guard.ValidateAsync(request.PassId, request.Domain, request.Server)));

        guardApi.MapPost("/use", async (GuardUseRequest request, SignupGuardService guard, PlanStore plans,
            PlanGrantStore grants, TimeProvider time, ILogger<SignupGuardService> logger, CancellationToken stopped) =>
        {
            var plan = request.WithoutCode ? await plans.GetAsync(SitePages.FreePlanId) : null;
            if (!await guard.UseAsync(request.PassId, request.Domain, request.Server, stopped,
                    plan != null ? [("plan", $"{plan.Name}, {plan.Storage}")] : null))
            {
                return new GuardUseResponse(false);
            }
            if (plan == null)
            {
                if (request.WithoutCode)
                {
                    logger.LogError("There is no '{free}' plan for {identity} to start on", SitePages.FreePlanId, request.Domain);
                }
                return new GuardUseResponse(true);
            }

            // Never in the way of the signup, as with a code's plan
            try
            {
                await grants.CreateAsync(request.Domain, plan, PlanGrantSource.Signup, $"signup:{Guid.NewGuid():N}", null,
                    time.GetUtcNow().ToUnixTimeMilliseconds(), note: "Signed up without a code");
            }
            catch (Exception e) when (e is InvalidInvitationCodeRequestException or Microsoft.Data.Sqlite.SqliteException)
            {
                logger.LogWarning(e, "Could not start {identity}'s subscription", request.Domain);
            }
            return new GuardUseResponse(true, new GuardStartPlan(plan.Id, plan.QuotaBytes, plan.PublicWebPresence));
        });

        guardApi.MapPost("/invitation-code", async (GuardCodeRequest request, SignupGuardService guard) =>
            new GuardCodeResponse(await guard.IsCodeRequiredAsync(request.Server)));

        guardApi.MapPost("/undo-use", async (GuardUseRequest request, SignupGuardService guard, PlanGrantStore grants) =>
        {
            await guard.UndoUseAsync(request.PassId, request.Domain, request.Server);
            if (DomainNames.Normalize(request.Domain) is { } identity)
            {
                await grants.UndoSignupAsync(identity, "signup:");
            }
            return Results.NoContent();
        });
    }

    private static string Text(GuardAnswer answer) => answer switch
    {
        GuardAnswer.Pass => "pass",
        GuardAnswer.Busy => "busy",
        _ => "later",
    };
}
