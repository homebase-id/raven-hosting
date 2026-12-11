// The embedded checkout: Mollie's new card form (beta), which takes the card, confirms it with the bank and sends the
// buyer on to /upgrade/paid, all from frames on this page. The server makes the checkout session it opens with.
(async () => {
  const form = document.getElementById("embedded-checkout");
  if (!form) return;

  const loading = document.getElementById("card-loading");
  const problem = document.getElementById("card-problem");
  const fallback = document.getElementById("card-fallback");

  // Nothing has been paid yet wherever this is used: it only runs before the card form is there
  const useFields = () => location.replace(form.dataset.fallback);

  if (!window.Mollie || typeof window.Mollie.Checkout !== "function") {
    useFields();
    return;
  }

  let token;
  try {
    const response = await fetch(form.dataset.session, {
      method: "POST",
      body: new URLSearchParams(new FormData(form)),
      headers: { Accept: "application/json" },
    });
    if (response.status === 503) {
      useFields();
      return;
    }
    const answer = await response.json();
    if (!response.ok) throw new Error(answer.error);
    token = answer.clientAccessToken;
  } catch (error) {
    loading.hidden = true;
    problem.textContent = (error instanceof TypeError || error instanceof SyntaxError ? "" : error.message) ||
      "The card form could not be loaded. Nothing was charged; please load the page again.";
    problem.hidden = false;
    return;
  }

  // A form that never says it is ready: offer the other one, but leave this one be, in case it is only slow
  const slow = setTimeout(() => { fallback.hidden = false; }, 12000);
  try {
    const checkout = window.Mollie.Checkout(token, { locale: "en-US" });
    await checkout.create("card-component").mount(document.getElementById("mollie-card"));
    clearTimeout(slow);
    loading.hidden = true;
    fallback.hidden = true;
  } catch (error) {
    clearTimeout(slow);
    console.error(error);
    useFields();
  }
})();
