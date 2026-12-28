"use strict";

const byId = id => document.getElementById(id);
const session = browserSession("owner");
let busy = false;

async function api(path, method = "GET", body) {
  const response = await fetch("/api/v1/" + path, {
    method, cache: "no-store", redirect: "error",
    headers: { ...session.headers, "Content-Type": "application/json" },
    body: JSON.stringify(body)
  });
  if (response.status === 401 || response.status === 403) {
    dismiss();
    byId("workspace").hidden = byId("logout").hidden = true;
    byId("login").hidden = false;
    throw new Error("Your session ended. Enter your current owner token.");
  }
  if (!response.ok) throw new Error("Request failed (" + response.status + "). Refresh and try again.");
  return response.status === 204 ? null : response.json();
}

function action(id, event, run) {
  byId(id).addEventListener(event, async e => {
    e.preventDefault();
    if (busy) return;
    busy = true;
    byId("error").hidden = true;
    const buttons = document.querySelectorAll("button");
    buttons.forEach(button => button.disabled = true);
    try {
      await run(e);
    } catch (error) {
      byId("error").textContent = error.message;
      byId("error").hidden = false;
    } finally {
      buttons.forEach(button => button.disabled = false);
      busy = false;
    }
  });
}

function dismiss() {
  byId("secret").value = "";
  byId("issued").hidden = true;
}

async function refresh() {
  const [usage, keys] = await Promise.all([api("usage"), api("keys")]);
  byId("name").textContent = usage.name;
  byId("usage").max = usage.dailyLimit;
  byId("usage").value = usage.requests;
  byId("requests").textContent = usage.requests + " / " + usage.dailyLimit;
  byId("remaining").textContent = Math.max(0, usage.dailyLimit - usage.requests) + " remaining · Resets at 00:00 UTC";
  byId("active").textContent = keys.filter(k => !k.revokedAtUtc).length;
  const list = byId("keys");
  list.replaceChildren();
  if (!keys.length) list.textContent = "No keys yet.";
  for (const key of keys) {
    const item = document.createElement("li");
    const info = document.createElement("div");
    const date = document.createElement("p");
    info.textContent = key.name;
    date.className = "note";
    date.textContent = (key.revokedAtUtc ? "Revoked " : "Created ") +
      new Date(key.revokedAtUtc || key.createdAtUtc).toLocaleString();
    info.append(date);
    item.append(info);
    if (!key.revokedAtUtc) {
      const revoke = document.createElement("button");
      revoke.className = "quiet";
      revoke.textContent = "Revoke";
      revoke.dataset.keyId = key.id;
      revoke.setAttribute("aria-label", "Revoke " + key.name);
      item.append(revoke);
    }
    list.append(item);
  }
}

async function openWorkspace() {
  byId("login").hidden = true;
  byId("logout").hidden = false;
  await refresh();
  byId("workspace").hidden = false;
}

action("login", "submit", async () => {
  const token = byId("owner").value.trim();
  byId("owner").value = "";
  if (!await session.login(token))
    throw new Error("Check the owner token. Application keys cannot open this workspace.");
  await openWorkspace();
});

action("create", "submit", async () => {
  if (!byId("issued").hidden) throw new Error("Save and dismiss your current key first.");
  const name = byId("keyName").value.trim();
  if (!name) throw new Error("Enter a key name.");
  const key = await api("keys", "POST", { name });
  byId("secret").value = key.apiKey;
  byId("copy").textContent = "Copy key";
  byId("issued").hidden = false;
  byId("keyName").value = "";
  await refresh();
});

action("keys", "click", async e => {
  const id = e.target.dataset.keyId;
  if (!id || !confirm("Revoke this key? Applications using it will lose access immediately.")) return;
  await api("keys/" + id, "DELETE");
  dismiss();
  await refresh();
});

action("copy", "click", async () => {
  byId("secret").select();
  try {
    await navigator.clipboard.writeText(byId("secret").value);
    byId("copy").textContent = "Copied";
  } catch { throw new Error("Copy the selected key manually."); }
});
action("dismiss", "click", dismiss);
action("refresh", "click", refresh);
action("logout", "click", async () => {
  dismiss();
  await session.logout();
});
session.restore().then(active => {
  if (active) return openWorkspace();
  byId("login").hidden = false;
}).catch(error => {
  byId("error").textContent = error.message;
  byId("error").hidden = false;
  byId("login").hidden = false;
});
byId("sample").textContent = 'curl -H "Authorization: Bearer $DOCUMIND_KEY" \\\n  ' + location.origin + '/api/v1/documents';
