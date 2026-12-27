"use strict";

const byId = id => document.getElementById(id);
const form = byId("login");
const field = byId("key");
const submit = byId("open");
const error = byId("error");
byId("logout").onclick = () => location.reload();
window.addEventListener("pageshow", event => {
  if (event.persisted) location.reload();
});

form.addEventListener("submit", async event => {
  event.preventDefault();
  const key = field.value.trim();
  field.value = "";
  error.hidden = true;
  submit.disabled = true;
  try {
    if (!/^dm_key_[0-9a-f]{64}$/i.test(key)) {
      throw Error("Enter your dm_key_ application key without the Bearer prefix.");
    }
    const response = await fetch("/swagger/v1/swagger.json", {
      headers: { Authorization: "Bearer " + key }, cache: "no-store", redirect: "error"
    });
    if ([401, 403].includes(response.status)) throw Error("Invalid or revoked API key.");
    if (!response.ok) throw Error("Check your daily quota or try again later.");
    const spec = await response.json();
    const ui = SwaggerUIBundle({
      spec, dom_id: "#swagger-ui", validatorUrl: null, persistAuthorization: false,
      queryConfigEnabled: false, docExpansion: "list",
      requestInterceptor: request => {
        const url = new URL(request.url, location.href);
        if (url.origin !== location.origin || !url.pathname.startsWith("/api/v1/")) {
          throw Error("Only this DocuMind API is allowed.");
        }
        request.redirect = "error";
        return request;
      }
    });
    ui.preauthorizeApiKey("Bearer", key);
    form.hidden = true;
    byId("logout").hidden = false;
  } catch (exception) {
    error.textContent = exception.message;
    error.hidden = false;
    field.focus();
  } finally {
    submit.disabled = false;
  }
});
submit.disabled = false;
