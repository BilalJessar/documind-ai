"use strict";

// The browser manages the HttpOnly cookie. No bearer credential is kept after login.
function browserSession(role) {
  const path = "/api/v1/session/" + role;
  const headers = { "X-DocuMind-Session": role };
  const channel = "BroadcastChannel" in window ? new BroadcastChannel("documind-" + role) : null;
  if (channel) channel.onmessage = () => location.reload();
  window.addEventListener("pageshow", event => {
    if (event.persisted) location.reload();
  });

  async function send(method, token) {
    const response = await fetch(path, {
      method, credentials: "same-origin", cache: "no-store", redirect: "error",
      headers: token ? { ...headers, Authorization: "Bearer " + token } : headers
    });
    if (response.status === 401 || response.status === 403) return false;
    if (response.status === 429) throw Error("Too many requests. Please wait before trying again.");
    if (!response.ok) throw Error("Session request failed. Please try again.");
    return true;
  }

  return {
    headers,
    restore: () => send("GET"),
    async login(token) {
      if (!token || !await send("POST", token)) return false;
      if (!await send("GET")) throw Error("Enable cookies for this site and try again.");
      channel?.postMessage("changed");
      return true;
    },
    async logout() {
      if (!await send("DELETE")) throw Error("Sign out failed. Please try again.");
      channel?.postMessage("changed");
      location.reload();
    }
  };
}
