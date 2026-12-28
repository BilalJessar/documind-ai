"use strict";

const byId = id => document.getElementById(id);
const session = browserSession("application");
const form = byId("login");
const field = byId("key");
const submit = byId("open");
const error = byId("error");
const logout = byId("logout");

function showError(exception) {
  error.textContent = exception.message;
  error.hidden = false;
}

logout.onclick = async () => {
  logout.disabled = true;
  try { await session.logout(); }
  catch (exception) { showError(exception); logout.disabled = false; }
};

async function openSwagger() {
  logout.hidden = false;
  const response = await fetch("/swagger/v1/swagger.json", {
    headers: session.headers, cache: "no-store", redirect: "error"
  });
  if ([401, 403].includes(response.status)) {
    logout.hidden = true;
    throw Error("Invalid or revoked API key.");
  }
  if (!response.ok) throw Error("Could not load the API. Please try again.");
  const spec = await response.json();
  // Only expose application operations. Local development also has a separate full UI.
  for (const path of Object.keys(spec.paths)) {
    if (!/^\/api\/v1\/(documents|chat)(\/|$)/.test(path)) delete spec.paths[path];
  }
  delete spec.security;
  delete spec.components.securitySchemes;
  SwaggerUIBundle({
    spec, dom_id: "#swagger-ui", validatorUrl: null, persistAuthorization: false,
    queryConfigEnabled: false, docExpansion: "list",
    requestInterceptor: request => {
      const url = new URL(request.url, location.href);
      if (url.origin !== location.origin || !/^\/api\/v1\/(documents|chat)(\/|$)/.test(url.pathname))
        throw Error("Only this DocuMind API is allowed.");
      request.redirect = "error";
      request.credentials = "same-origin";
      Object.assign(request.headers, session.headers);
      return request;
    },
    responseInterceptor: response => {
      if (response.status === 401) location.reload();
      return response;
    }
  });
  form.hidden = true;
}

form.addEventListener("submit", async event => {
  event.preventDefault();
  const key = field.value.trim();
  field.value = "";
  error.hidden = true;
  submit.disabled = true;
  try {
    if (!/^dm_key_[0-9a-f]{64}$/i.test(key))
      throw Error("Enter your dm_key_ application key without the Bearer prefix.");
    if (!await session.login(key)) throw Error("Invalid or revoked API key.");
    await openSwagger();
  } catch (exception) {
    showError(exception);
    field.focus();
  } finally {
    submit.disabled = false;
  }
});

session.restore().then(active => {
  if (active) return openSwagger();
  form.hidden = false;
}).catch(exception => {
  showError(exception);
  form.hidden = false;
}).finally(() => { submit.disabled = false; });
