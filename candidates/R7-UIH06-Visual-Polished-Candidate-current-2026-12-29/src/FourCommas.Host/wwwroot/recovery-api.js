window.fourCommasRecoveryApi = {
    async readSyntheticExit(dealId) {
        const response = await fetch("/api/v1/deals/" + encodeURIComponent(dealId) + "/synthetic-exit", {
            method: "GET", credentials: "same-origin", cache: "no-store", redirect: "error",
            headers: { "Accept": "application/json" }
        });
        return { ok: response.ok, body: response.ok ? await response.text() : null };
    },
    async request(method, path, body) {
        const options = { method, credentials: "same-origin", headers: { "Accept": "application/json" } };
        if (body !== null && body !== undefined) {
            options.headers["Content-Type"] = "application/json";
            options.body = JSON.stringify(body);
        }
        const response = await fetch(path, options);
        let data = null;
        try { data = await response.json(); } catch { }
        return { ok: response.ok, status: response.status, data };
    }
};
