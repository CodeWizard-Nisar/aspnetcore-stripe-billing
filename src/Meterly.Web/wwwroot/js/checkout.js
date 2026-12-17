// Starts checkout from a plan card.
//
// WHY fetch() and a manual redirect rather than a plain <form method="post">: the endpoint
// answers with JSON, including an attempt id worth showing when something fails. A form
// post would need the server to redirect on success and render an error page on failure,
// which means the one endpoint has to serve both browsers and API clients. Keeping it
// JSON-only keeps its contract single.
//
// Note what this file does NOT contain: any price, amount, or Stripe key. It sends one
// opaque plan key and follows wherever the server points it.
(function () {
    "use strict";

    function setBusy(button, busy) {
        button.disabled = busy;
        button.dataset.originalText ??= button.textContent;
        button.textContent = busy ? "Starting\u2026" : button.dataset.originalText;
    }

    function showError(button, message) {
        let note = button.parentElement.querySelector(".checkout-error");

        if (!note) {
            note = document.createElement("p");
            note.className = "checkout-error small text-danger mt-2 mb-0";
            button.parentElement.appendChild(note);
        }

        note.textContent = message;
    }

    async function startCheckout(button) {
        const planKey = button.dataset.planKey;

        setBusy(button, true);
        showError(button, "");

        try {
            const response = await fetch("/billing/checkout", {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ planKey: planKey }),
            });

            if (response.status === 401) {
                // The cookie expired, or they were never signed in. Send them to sign in
                // and come back. returnUrl is a local path, which the sign-in page
                // validates with Url.IsLocalUrl before honouring.
                window.location.href =
                    "/Account/SignIn?returnUrl=" + encodeURIComponent(window.location.pathname);
                return;
            }

            const payload = await response.json().catch(() => null);

            if (!response.ok) {
                // Problem details: `title` is the short human-readable summary. A 503 says
                // to try again, a 500 says it will not help — the server already decided
                // which, so the UI just relays it rather than guessing from the status.
                showError(button, payload?.title ?? "Checkout could not be started.");
                setBusy(button, false);
                return;
            }

            if (payload?.redirectUrl) {
                // Leaving our site for Stripe's hosted page. The auth cookie is SameSite=Lax
                // precisely so it survives the top-level GET navigation back.
                window.location.href = payload.redirectUrl;
                return;
            }

            showError(button, "Checkout started but no redirect was returned.");
            setBusy(button, false);
        } catch {
            // A network failure in the BROWSER, which is a different thing from the server
            // failing to reach Stripe. Nothing is known about whether the attempt was
            // recorded, so the honest message is "try again" and the row, if it exists,
            // is reconciliation's problem.
            showError(button, "Could not reach the server. Please try again.");
            setBusy(button, false);
        }
    }

    document.addEventListener("click", function (event) {
        const button = event.target.closest(".js-checkout");

        if (button) {
            event.preventDefault();
            startCheckout(button);
        }
    });
})();
