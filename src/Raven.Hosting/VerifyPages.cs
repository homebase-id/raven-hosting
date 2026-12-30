using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Raven.Hosting.Components;

namespace Raven.Hosting;

/// <summary>
/// Verifying with a card for a public page (/account/verify), signed in: the offer, the card form, and what came of it.
/// The rules are <see cref="VerificationService"/>'s.
/// </summary>
public static class VerifyPages
{
    public const string Root = AccountPages.Root + "/verify";

    /// <summary>The same for someone come for a public page, not on the way to a plan: from the banner, the prompt
    /// after signing in, or their Homebase</summary>
    public const string Offer = Root + "?offer=true";
    public const string Card = Root + "/card";
    public const string Session = Root + "/session";
    public const string Later = Root + "/later";
    public const string On = Root + "/on";

    /// <summary>Where Mollie's new card form tells whether "Save this card for later" is ticked</summary>
    public const string Keep = Root + "/keep";

    private const string ProblemDeclined = "declined";
    private const string ProblemCardUsed = "card-used";

    private const string TooManyTries = "You have tried too many times today. Please try again tomorrow.";

    /// <summary>Where the owner picks the theme their public page shows with</summary>
    public static string ThemeUrl(string identity) => $"https://{identity}/owner/profile/homepage";

    public static void Map(WebApplication app)
    {
        // The offer; or, verified, on to the $0 plan they verified for, or else that it is on. offer: come for
        // the page, not on the way to a plan
        app.MapGet(Root, async (HttpContext context, bool? offer, IAntiforgery antiforgery) =>
        {
            if (offer == true)
            {
                UpgradePage.ForgetVerifyingFor(context);
            }
            var (who, refusal, state) = await GateAsync(context);
            return (offer == true ? null : OnToPlan(context, state)) ?? refusal ?? UpgradePage.Show<VerifyPage>(new
            {
                who!.Identity,
                Antiforgery = antiforgery.GetAndStoreTokens(context),
            });
        });

        // "Not now": not shown after signing in again for a while. The form is read so the antiforgery token is checked
        app.MapPost(Later, async (HttpContext context, IFormCollection form, UpgradeOptions options,
            UpgradeSession session, VerificationService verifications) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }
            UpgradePage.ForgetVerifyingFor(context);
            if (session.Read(context) is { } signedIn)
            {
                await verifications.DismissAsync(signedIn.Identity);
            }
            return Results.Redirect(AccountPages.Root);
        });

        // Verified, but their host has their page off: on again. The form is read so the antiforgery token is checked
        app.MapPost(On, async (HttpContext context, IFormCollection form, UpgradeOptions options,
            UpgradeSession session, VerificationService verifications) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }
            if (session.Read(context) is not { } signedIn)
            {
                return SignIn();
            }
            var isOn = await verifications.TurnPageOnAsync(signedIn.Identity);
            Logger(context).LogInformation("{identity} turned their public page on: {result}", signedIn.Identity,
                isOn ? "on" : "still off");
            return isOn
                ? new Notice(AccountPages.Root, done: "Your public profile and blog are on.")
                : new Notice(AccountPages.Root, error: "We could not turn on your public profile and blog just now. " +
                                                       "Please try again in a few minutes.");
        });

        // Mollie's card form, as on the checkout. problem says why the last try did not go through
        app.MapGet(Card, async (HttpContext context, string? problem, MollieOptions mollie,
            IAntiforgery antiforgery) =>
        {
            var (_, refusal, state) = await GateAsync(context);
            return OnToPlan(context, state) ?? refusal ?? UpgradePage.Show<VerifyCardPage>(new
            {
                Mollie = mollie,
                Antiforgery = antiforgery.GetAndStoreTokens(context),
                Problem = problem switch
                {
                    ProblemDeclined => "That did not work: the card was declined, or not confirmed with your bank. Try " +
                                       "again, or use another card.",
                    ProblemCardUsed => $"That card has already verified {VerificationService.IdentitiesPerCard} identities. " +
                                       "Use another card.",
                    _ => null,
                },
            });
        });

        // The card form (checkout-embedded.js): a checkout session to open it with, as JSON. There is no amount to
        // choose: the check is always for $0
        app.MapPost(Session, async (HttpContext context, IFormCollection form, VerificationService verifications) =>
        {
            var (who, _, _) = await GateAsync(context);
            if (who is not { } signedIn)
            {
                return UpgradePage.Refused(StatusCodes.Status403Forbidden, "Load this page again to see where you stand.");
            }

            try
            {
                var token = await verifications.StartSessionAsync(signedIn.Identity, form["keepCard"] == "true",
                    id => DoneUrl(context, id));
                return UpgradePage.CardSession(context, token);
            }
            catch (TooManyTriesException)
            {
                return UpgradePage.Refused(StatusCodes.Status429TooManyRequests, TooManyTries);
            }
            catch (Exception e) when (MollieException.IsUnreachable(e))
            {
                Logger(context).LogWarning("{identity} could not start a card check session: {error}", signedIn.Identity,
                    e.Message);
                return UpgradePage.Refused(StatusCodes.Status503ServiceUnavailable, "We could not reach our payment provider just now.");
            }
        });

        // "Save this card for later" ticked or not, while Mollie's new card form is open (checkout-embedded.js)
        app.MapPost(Keep, async (HttpContext context, IFormCollection form, VerificationService verifications) =>
        {
            var (who, _, _) = await GateAsync(context);
            if (who is not { } signedIn)
            {
                return UpgradePage.Refused(StatusCodes.Status403Forbidden, "Load this page again to see where you stand.");
            }
            return await verifications.SetKeepCardAsync(signedIn.Identity, form["keepCard"] == "true")
                ? Results.NoContent()
                : UpgradePage.Refused(StatusCodes.Status409Conflict, "Load this page again to save the card.");
        });

        // Back from the card form, or from confirming with the bank
        app.MapGet($"{Root}/done", async (HttpContext context, long? check, UpgradeOptions options,
            UpgradeSession session, VerificationService verifications) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }
            if (session.Read(context) is not { } signedIn)
            {
                return SignIn();
            }
            if (check == null || await verifications.CheckOfAsync(signedIn.Identity, check.Value) is not { } found)
            {
                return UpgradePage.Message(StatusCodes.Status404NotFound, "Not found", "We could not find that card check.");
            }

            var outcome = CardCheckOutcome.Waiting;
            try
            {
                outcome = await verifications.SettleAsync(found);
            }
            catch (Exception e) when (MollieException.IsUnreachable(e))
            {
                // The worker asks again shortly
                Logger(context).LogWarning("Card check {id}: could not ask Mollie how it stands: {error}", found.Id, e.Message);
            }

            return outcome switch
            {
                CardCheckOutcome.Verified => Results.Redirect(Root),
                CardCheckOutcome.Waiting => UpgradePage.Message(StatusCodes.Status202Accepted, "Checking your card",
                    "Your bank has yet to answer, which usually takes a minute. Nothing is charged.", "Check again",
                    $"{Root}/done?check={found.Id}"),
                CardCheckOutcome.CardUsed => Results.Redirect($"{Card}?problem={ProblemCardUsed}"),
                _ => Results.Redirect($"{Card}?problem={ProblemDeclined}"),
            };
        });
    }

    //

    // On to the $0 plan they came to verify for, once they are verified, or turn out to have a page and need not be; null
    // when they came for no plan
    private static IResult? OnToPlan(HttpContext context, VerifyState? state) =>
        state is (VerifyState.Verified or VerifyState.HasPage) &&
        context.RequestServices.GetRequiredService<UpgradeSession>().Read(context) is { } signedIn &&
        UpgradePage.TakeVerifiedFor(context, signedIn.Identity) is { } plan
            ? Results.Redirect(plan)
            : null;

    // Who is signed in, if they can verify; or else the page that says why not
    private static async Task<(UpgradeSession.Data? Who, IResult? Refusal, VerifyState? State)> GateAsync(HttpContext context)
    {
        var services = context.RequestServices;
        if (!services.GetRequiredService<UpgradeOptions>().Enabled)
        {
            return (null, Results.NotFound(), null);
        }
        var session = services.GetRequiredService<UpgradeSession>();
        if (session.Read(context) is not { } signedIn)
        {
            return (null, SignIn(), null);
        }

        var verifications = services.GetRequiredService<VerificationService>();
        var state = await verifications.StateAsync(signedIn.Identity, null);
        if (state == VerifyState.Unknown)
        {
            var located = await UpgradePage.LocateAsync(context, signedIn, session, services.GetRequiredService<PlanService>());
            if (located.Error != null)
            {
                return (null, located.Error, null);
            }
            state = await verifications.StateAsync(signedIn.Identity, located.Now);
        }
        var (who, refusal) = state switch
        {
            VerifyState.Offered or VerifyState.OfferedMore or VerifyState.SharedPage => (signedIn, (IResult?)null),
            VerifyState.Verified => (null, UpgradePage.Show<VerifiedPage>(new
            {
                signedIn.Identity,
                HasEmail = await verifications.HasEmailAsync(signedIn.Identity),
            })),
            VerifyState.HasPage => (null, UpgradePage.Message(StatusCodes.Status200OK, "You have a public profile and blog",
                "Your plan already comes with a public profile and blog, so there is nothing to do.", "Your plan", AccountPages.Root)),
            VerifyState.Closed => (null, UpgradePage.Message(StatusCodes.Status403Forbidden, "Coming soon",
                "Verifying with a card opens soon.", "Your plan", AccountPages.Root)),
            VerifyState.Blocked => (null, UpgradePage.Message(StatusCodes.Status403Forbidden, "Not available",
                "Your public profile and blog cannot be turned on here. Contact us if you think that is wrong.", "Your plan",
                AccountPages.Root)),
            _ => (null, UpgradePage.Message(StatusCodes.Status503ServiceUnavailable, "Not just now",
                "We could not check your plan just now. Please try again in a few minutes.", "Your plan", AccountPages.Root)),
        };
        return (who, refusal, state);
    }

    private static string DoneUrl(HttpContext context, long check) =>
        $"{context.Request.Scheme}://{context.Request.Host}{Root}/done?check={check}";

    private static IResult SignIn() => Results.Redirect(SitePages.SignInThen(UpgradePage.NextVerify));

    private static ILogger Logger(HttpContext context) =>
        context.RequestServices.GetRequiredService<ILogger<VerificationService>>();
}
