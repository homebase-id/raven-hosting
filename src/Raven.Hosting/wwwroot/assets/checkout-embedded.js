// Mollie's card form, which takes the card, confirms it with the bank and sends the buyer on to the page the session
// names, all from frames on this page. The server makes the checkout session it opens with.
(async () => {
  const form = document.getElementById("embedded-checkout");
  if (!form) return;

  const loading = document.getElementById("card-loading");
  const problem = document.getElementById("card-problem");

  // Tells the server how the card form fares, for its log. Nothing waits for it, or fails with it
  let attempt;
  const tell = (event, detail) => {
    const body = new URLSearchParams(new FormData(form));
    body.set("page", new URL(form.dataset.session, location.href).pathname);
    body.set("event", event);
    if (attempt) body.set("attempt", attempt);
    if (detail) body.set("problem", String(detail).slice(0, 300));
    try {
      fetch(form.dataset.events, { method: "POST", body, keepalive: true }).catch(() => {});
    } catch {}
  };

  // "Save this card for later", where there is one: Mollie's button sends nothing of this page's, so the server is told as
  // it changes (the box is off while it is being told, so it reads as sent)
  const keep = form.elements.keepCard;
  if (keep && form.dataset.keep) {
    keep.addEventListener("change", async () => {
      keep.disabled = true;
      try {
        const response = await fetch(form.dataset.keep, {
          method: "POST",
          body: new URLSearchParams([...new FormData(form)].concat(keep.checked ? [["keepCard", "true"]] : [])),
        });
        if (!response.ok) throw new Error();
      } catch {
        keep.checked = !keep.checked;
        problem.textContent = "We could not save that choice. Load the page again to try once more.";
        problem.hidden = false;
      } finally {
        keep.disabled = false;
      }
    });
  }

  // Nothing has been paid yet wherever this is used: it only runs before the card form is there
  const cannotLoad = (message) => {
    loading.hidden = true;
    problem.textContent = message || "We couldn't load the card form. Please try again in a moment.";
    problem.hidden = false;
  };

  if (!window.Mollie || typeof window.Mollie.Checkout !== "function") {
    tell("not-loaded", "mollie.js is not there");
    cannotLoad();
    return;
  }

  let token;
  try {
    const response = await fetch(form.dataset.session, {
      method: "POST",
      body: new URLSearchParams(new FormData(form)),
      headers: { Accept: "application/json" },
    });
    const answer = await response.json();
    if (!response.ok) throw new Error(answer.error);
    token = answer.clientAccessToken;
    attempt = answer.attempt;
  } catch (error) {
    tell("not-loaded", error);
    cannotLoad(error instanceof TypeError || error instanceof SyntaxError ? "" : error.message);
    return;
  }

  try {
    const checkout = window.Mollie.Checkout(token, { locale: "en-US" });
    // Only listened to: the payment goes on unless it is asked to wait
    checkout.on("submit", () => tell("submitted"));
    await checkout.create("card-component").mount(document.getElementById("mollie-card"));
    loading.hidden = true;
  } catch (error) {
    console.error(error);
    tell("not-loaded", error);
    cannotLoad();
  }
})();
