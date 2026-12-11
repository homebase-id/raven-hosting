// The checkout's card fields: Mollie's own, each in a frame from js.mollie.com, so the card number never reaches this
// page or the server. On submit Mollie gives a single-use card token, which is all the form sends.
(function () {
  var form = document.getElementById("card-form");
  if (!form || typeof Mollie !== "function") {
    return;
  }

  var mollie = Mollie(form.dataset.profile, {
    locale: "en_US",
    testmode: form.dataset.testmode === "true",
  });

  // The frames cannot take the site's stylesheet: only these, in the brand's colours
  var styles = {
    base: { color: "#2a0f1f", fontSize: "16px", "::placeholder": { color: "#6e6266" } },
    invalid: { color: "#d13438" },
  };

  ["cardHolder", "cardNumber", "expiryDate", "verificationCode"].forEach(function (type) {
    var id = type.replace(/[A-Z]/g, function (c) { return "-" + c.toLowerCase(); });
    var component = mollie.createComponent(type, { styles: styles });
    component.mount("#" + id);
    var error = document.getElementById(id + "-error");
    component.addEventListener("change", function (event) {
      error.textContent = event.error && event.touched ? event.error : "";
    });
  });

  var problem = document.getElementById("card-problem");
  var button = form.querySelector("button[type=submit]");

  form.addEventListener("submit", async function (event) {
    event.preventDefault();
    problem.hidden = true;
    button.disabled = true;

    var result = await mollie.createToken();
    if (result.error) {
      problem.textContent = result.error.message;
      problem.hidden = false;
      button.disabled = false;
      return;
    }

    form.elements.cardToken.value = result.token;
    form.submit();
  });
})();
