(() => {
    "use strict";

    const supported = Boolean(
        window.isSecureContext &&
        window.PublicKeyCredential &&
        navigator.credentials &&
        navigator.credentials.create &&
        navigator.credentials.get);

    function csrfToken() {
        const input = document.querySelector('input[name="__RequestVerificationToken"]');
        return input ? input.value : "";
    }

    function fromBase64Url(value) {
        const normalized = value.replace(/-/g, "+").replace(/_/g, "/");
        const padded = normalized + "=".repeat((4 - (normalized.length % 4)) % 4);
        const binary = atob(padded);
        const bytes = new Uint8Array(binary.length);
        for (let index = 0; index < binary.length; index += 1) {
            bytes[index] = binary.charCodeAt(index);
        }
        return bytes.buffer;
    }

    function toBase64Url(buffer) {
        const bytes = new Uint8Array(buffer);
        let binary = "";
        for (const byte of bytes) {
            binary += String.fromCharCode(byte);
        }
        return btoa(binary)
            .replace(/\+/g, "-")
            .replace(/\//g, "_")
            .replace(/=+$/g, "");
    }

    async function postJson(url, body) {
        const response = await fetch(url, {
            method: "POST",
            credentials: "same-origin",
            cache: "no-store",
            headers: {
                "Accept": "application/json",
                "Content-Type": "application/json",
                "X-CSRF-TOKEN": csrfToken(),
            },
            body: JSON.stringify(body),
        });

        let payload = null;
        try {
            payload = await response.json();
        } catch {
            // Leave the payload empty; the status code still tells us it failed.
        }

        if (!response.ok) {
            throw new Error((payload && payload.error) || "The request could not be completed.");
        }
        return payload || {};
    }

    function prepareCreationOptions(options) {
        options.challenge = fromBase64Url(options.challenge);
        options.user.id = fromBase64Url(options.user.id);
        if (Array.isArray(options.excludeCredentials)) {
            for (const credential of options.excludeCredentials) {
                credential.id = fromBase64Url(credential.id);
            }
        }
        return options;
    }

    function prepareRequestOptions(options) {
        options.challenge = fromBase64Url(options.challenge);
        if (Array.isArray(options.allowCredentials)) {
            for (const credential of options.allowCredentials) {
                credential.id = fromBase64Url(credential.id);
            }
        }
        return options;
    }

    function creationResponse(credential) {
        return {
            id: credential.id,
            rawId: toBase64Url(credential.rawId),
            type: credential.type,
            response: {
                clientDataJSON: toBase64Url(credential.response.clientDataJSON),
                attestationObject: toBase64Url(credential.response.attestationObject),
                transports: credential.response.getTransports
                    ? credential.response.getTransports()
                    : [],
            },
            clientExtensionResults: credential.getClientExtensionResults(),
        };
    }

    function assertionResponse(credential) {
        const response = {
            clientDataJSON: toBase64Url(credential.response.clientDataJSON),
            authenticatorData: toBase64Url(credential.response.authenticatorData),
            signature: toBase64Url(credential.response.signature),
        };
        if (credential.response.userHandle) {
            response.userHandle = toBase64Url(credential.response.userHandle);
        }
        return {
            id: credential.id,
            rawId: toBase64Url(credential.rawId),
            type: credential.type,
            response,
            clientExtensionResults: credential.getClientExtensionResults(),
        };
    }

    function messages(element) {
        return {
            waiting: element.dataset.msgWaiting || "Waiting for your passkey…",
            unsupported: element.dataset.msgUnsupported || "This browser does not support passkeys.",
            cancelled: element.dataset.msgCancelled || "The passkey prompt was cancelled or timed out.",
            failed: element.dataset.msgFailed || "Passkey sign-in failed.",
            invalid: element.dataset.msgInvalid || "That passkey is already registered for this account.",
            security: element.dataset.msgSecurity || "The passkey domain does not match this address.",
        };
    }

    function friendlyError(error, text) {
        if (!error) return text.failed;
        if (error.name === "NotAllowedError" || error.name === "AbortError") {
            return text.cancelled;
        }
        if (error.name === "InvalidStateError") {
            return text.invalid;
        }
        if (error.name === "SecurityError") {
            return text.security;
        }
        return error.message || text.failed;
    }

    const loginButton = document.querySelector("[data-passkey-login]");
    if (loginButton) {
        const status = document.getElementById("passkey-login-status");
        const text = messages(loginButton);
        if (!supported) {
            loginButton.disabled = true;
            if (status) status.textContent = text.unsupported;
        } else {
            loginButton.addEventListener("click", async () => {
                loginButton.disabled = true;
                if (status) status.textContent = text.waiting;
                try {
                    const username = document.getElementById("Username")?.value?.trim() || "";
                    const options = await postJson("/login/passkey/options", {
                        username,
                        returnUrl: loginButton.dataset.returnUrl || "",
                    });
                    const credential = await navigator.credentials.get({
                        publicKey: prepareRequestOptions(options),
                    });
                    const result = await postJson(
                        "/login/passkey/complete",
                        assertionResponse(credential));
                    window.location.assign(result.redirect || "/");
                } catch (error) {
                    if (status) status.textContent = friendlyError(error, text);
                    loginButton.disabled = false;
                }
            });
        }
    }

    const registerForm = document.querySelector("[data-passkey-register]");
    if (registerForm) {
        const status = document.getElementById("passkey-register-status");
        const submit = registerForm.querySelector('button[type="submit"]');
        const text = messages(registerForm);
        if (!supported) {
            if (submit) submit.disabled = true;
            if (status) status.textContent = text.unsupported;
        } else {
            registerForm.addEventListener("submit", async (event) => {
                event.preventDefault();
                if (submit) submit.disabled = true;
                if (status) status.textContent = text.waiting;
                try {
                    const label = document.getElementById("PasskeyLabel")?.value?.trim() || "";
                    const currentPassword = document.getElementById("PasskeyPassword")?.value || "";
                    const options = await postJson("/account/passkeys/options", {
                        label,
                        currentPassword,
                    });
                    const credential = await navigator.credentials.create({
                        publicKey: prepareCreationOptions(options),
                    });
                    await postJson("/account/passkeys/complete", creationResponse(credential));
                    window.location.reload();
                } catch (error) {
                    if (status) status.textContent = friendlyError(error, text);
                    const password = document.getElementById("PasskeyPassword");
                    if (password) password.value = "";
                    if (submit) submit.disabled = false;
                }
            });
        }
    }
})();
