// App version shown in the footer on all Surrender Flow Strategy pages.
const APP_VERSION = "1.1";

const appVersionEl = document.getElementById("appVersion");
if (appVersionEl) {
    appVersionEl.textContent = "v" + APP_VERSION;
}
