using System.Text;
using System.Text.Json;

namespace PRWatch.Tests;

/// <summary>A small stand-in for the browser and the page server (job 1090), without a package: it parses the served
/// <c>index.html</c>, runs the served scripts whole, as the browser does, and answers <c>fetch</c> from a table of
/// machines. Clock and timers are fakes. An answer only takes microtasks, so after <c>settle()</c> every load that isn't
/// held is done.</summary>
internal static class PageStandIn
{
    /// <summary>A program for <c>node</c> that loads the page and then runs <paramref name="steps"/>, the body of an
    /// async function whose result it prints as JSON. <paramref name="server"/> runs before the page loads.</summary>
    public static string Program(string html, IEnumerable<string> scripts, string server, string steps)
    {
        StringBuilder program = new();
        program.Append(Browser).Append(Server).Append(server);
        program.Append("\nload(").Append(JsonSerializer.Serialize(html)).Append(");\n");
        foreach (string script in scripts)
        {
            program.Append("require(\"node:vm\").runInThisContext(").Append(JsonSerializer.Serialize(script))
                .Append(");\n");
        }

        program.Append("(async () => {\n").Append(steps).Append("\n})().then(\n")
            .Append("  (result) => process.stdout.write(JSON.stringify(result)),\n")
            .Append("  (error) => { console.error(error); process.exitCode = 1; });\n");
        return program.ToString();
    }

    private const string Browser = """
        // Every write into a live region: its id, its text afterwards and whether the region was shown at that moment.
        const writes = [];
        let listening = false;
        let focused = null;

        class Text {
          constructor(text) { this.text = text; this.parent = null; }
          get textContent() { return this.text; }
          cloneNode() { return new Text(this.text); }
        }

        class Element {
          constructor(tag) {
            this.tag = tag;
            this.attributes = new Map();
            this.childNodes = [];
            this.parent = null;
            this.listeners = [];
            this.dataset = {};
            this.checked = false;
            this.disabled = false;
            this.selected = false;
          }
          get id() { return this.attributes.get("id") || ""; }
          set id(value) { this.attributes.set("id", value); }
          get className() { return this.attributes.get("class") || ""; }
          set className(value) { this.attributes.set("class", value); }
          get htmlFor() { return this.attributes.get("for") || ""; }
          set htmlFor(value) { this.attributes.set("for", value); }
          get hidden() { return this.attributes.has("hidden"); }
          set hidden(value) {
            if (value) { this.attributes.set("hidden", ""); } else { this.attributes.delete("hidden"); }
          }
          get ariaLabel() { return this.getAttribute("aria-label"); }
          set ariaLabel(value) { this.reflect("aria-label", value); }
          get ariaLevel() { return this.getAttribute("aria-level"); }
          set ariaLevel(value) { this.reflect("aria-level", value); }
          reflect(name, value) {
            if (value === null) { this.removeAttribute(name); } else { this.setAttribute(name, value); }
          }
          get classList() {
            const names = () => this.className.split(" ").filter(name => name !== "");
            const write = (list) => { this.className = list.join(" "); };
            return {
              contains: (name) => names().includes(name),
              add: (...added) => write([...new Set([...names(), ...added])]),
              remove: (...gone) => write(names().filter(name => !gone.includes(name))),
              toggle: (name, on) => {
                const wanted = on === undefined ? !names().includes(name) : on;
                write(wanted ? [...new Set([...names(), name])] : names().filter(one => one !== name));
              },
            };
          }
          get children() { return this.childNodes.filter(node => node instanceof Element); }
          get childElementCount() { return this.children.length; }
          hasChildNodes() { return this.childNodes.length > 0; }
          get textContent() { return this.childNodes.map(node => node.textContent).join(""); }
          set textContent(value) {
            this.empty();
            if (String(value) !== "") { this.adopt(new Text(String(value))); }
            this.wrote();
          }
          set innerHTML(value) { throw new Error("innerHTML is never written"); }
          empty() {
            for (const node of this.childNodes) { node.parent = null; }
            this.childNodes = [];
          }
          adopt(node) {
            const child = typeof node === "string" ? new Text(node) : node;
            if (child.parent) { child.parent.childNodes = child.parent.childNodes.filter(one => one !== child); }
            child.parent = this;
            this.childNodes.push(child);
          }
          append(...nodes) { nodes.forEach(node => this.adopt(node)); this.wrote(); }
          replaceChildren(...nodes) { this.empty(); nodes.forEach(node => this.adopt(node)); this.wrote(); }
          remove() {
            if (this.parent) {
              const parent = this.parent;
              parent.childNodes = parent.childNodes.filter(node => node !== this);
              this.parent = null;
              parent.wrote();
            }
          }
          wrote() {
            if (!listening) { return; }
            for (let node = this; node; node = node.parent) {
              if (node.isConnected && ["status", "alert"].includes(node.getAttribute("role"))) {
                writes.push({ id: node.id, text: node.textContent, shown: isShown(node) });
              }
            }
          }
          getAttribute(name) { return this.attributes.has(name) ? this.attributes.get(name) : null; }
          setAttribute(name, value) { this.attributes.set(name, String(value)); }
          removeAttribute(name) { this.attributes.delete(name); }
          cloneNode(deep) {
            const copy = new Element(this.tag);
            copy.attributes = new Map(this.attributes);
            copy.dataset = { ...this.dataset };
            copy.checked = this.checked;
            copy.disabled = this.disabled;
            if (deep) { this.childNodes.forEach(node => copy.adopt(node.cloneNode(true))); }
            return copy;
          }
          contains(other) {
            for (let node = other; node; node = node.parent) { if (node === this) { return true; } }
            return false;
          }
          get isConnected() { return root.contains(this); }
          all() { return this.children.flatMap(child => [child, ...child.all()]); }
          querySelectorAll(selector) {
            const fits = selector === "[id]" ? (node) => node.id !== ""
              : /^\.[\w-]+$/.test(selector) ? (node) => node.classList.contains(selector.slice(1))
              : /^[a-z0-9]+$/.test(selector) ? (node) => node.tag === selector : null;
            if (!fits) { throw new Error("The stand-in doesn't know the selector " + selector); }
            return this.all().filter(fits);
          }
          querySelector(selector) { return this.querySelectorAll(selector)[0] || null; }
          get options() { return this.all().filter(node => node.tag === "option"); }
          get selectedOptions() {
            const chosen = this.options.filter(option => option.selected);
            return chosen.length > 0 || this.attributes.has("multiple") ? chosen : this.options.slice(0, 1);
          }
          get value() {
            if (this.tag === "select") { return this.selectedOptions.length ? this.selectedOptions[0].value : ""; }
            return this.attributes.has("value") ? this.attributes.get("value") : "";
          }
          set value(value) {
            if (this.tag === "select") {
              this.options.forEach(option => { option.selected = option.value === String(value); });
            } else {
              this.attributes.set("value", String(value));
            }
          }
          focus() { focused = this; }
          addEventListener(type, listener) { this.listeners.push({ type, listener }); }
          fire(type) {
            const event = { type, target: this, preventDefault() {} };
            // What a user enters in a field reaches the form too, as in a browser.
            for (let node = this; node; node = ["input", "change"].includes(type) ? node.parent : null) {
              node.listeners.filter(one => one.type === type).forEach(one => one.listener(event));
            }
          }
        }

        const root = new Element("document");
        const isShown = (node) => {
          for (let one = node; one !== root; one = one.parent) { if (!one || one.hidden) { return false; } }
          return true;
        };

        // Reads the page's own HTML, which is well formed; anything else ends the test.
        function load(html) {
          const entities = { lt: "<", gt: ">", amp: "&", quot: "\"" };
          const plain = (text) => text.replace(/&(\w+);/g, (all, name) => {
            if (!(name in entities)) { throw new Error("The stand-in doesn't know " + all); }
            return entities[name];
          });
          let open = root;
          for (const [, close, tag, attributes, text] of
            html.matchAll(/<!doctype[^>]*>|<(\/?)([a-z][a-z0-9]*)([^>]*)>|([^<]+)/gi)) {
            if (text !== undefined) {
              if (text.trim() !== "") { open.adopt(new Text(plain(text))); }
            } else if (close) {
              if (open.tag !== tag) { throw new Error("</" + tag + "> closes <" + open.tag + ">"); }
              open = open.parent;
            } else if (tag) {
              const node = new Element(tag);
              for (const [, name, value] of attributes.matchAll(/([\w-]+)(?:="([^"]*)")?/g)) {
                node.attributes.set(name, plain(value || ""));
              }
              open.adopt(node);
              if (!["meta", "link", "input"].includes(tag)) { open = node; }
            }
          }
          if (open !== root) { throw new Error("<" + open.tag + "> isn't closed"); }
          listening = true;
        }

        let now = Date.parse("2026-12-28T12:00:00Z");
        const timers = new Map();
        let lastTimer = 0;
        const addTimer = (act, delay, every) => {
          lastTimer += 1;
          timers.set(lastTimer, { act, at: now + delay, every });
          return lastTimer;
        };
        const stored = new Map([["prwatch-token", "test-token"]]);
        const later = setImmediate;
        const globals = {
          document: {
            visibilityState: "visible",
            createElement: (tag) => new Element(tag),
            getElementById: (id) => root.all().find(node => node.id === id) || null,
            querySelector: (selector) => root.querySelector(selector),
            querySelectorAll: (selector) => root.querySelectorAll(selector),
            addEventListener() {},
            get body() { return root.querySelector("body"); },
            // As in a browser, an element that is gone or disabled has lost the focus.
            get activeElement() {
              return focused !== null && focused.isConnected && !focused.disabled ? focused : this.body;
            },
          },
          navigator: {},
          localStorage: {
            getItem: (key) => stored.has(key) ? stored.get(key) : null,
            setItem: (key, value) => { stored.set(key, value); },
            removeItem: (key) => { stored.delete(key); },
          },
          setTimeout: (act, delay) => addTimer(act, delay, 0),
          setInterval: (act, delay) => addTimer(act, delay, delay),
          clearTimeout: (id) => { timers.delete(id); },
          clearInterval: (id) => { timers.delete(id); },
          fetch: (path, options) => serve(path, options || {}),
        };
        for (const [name, value] of Object.entries(globals)) {
          Object.defineProperty(globalThis, name, { value, configurable: true, writable: true });
        }
        Date.now = () => now;

        """;

    private const string Server = """
        const Laptop = "a1b2c3".padEnd(64, "0");
        const Studio = "d4e5f6".padEnd(64, "0");
        const Head = "0123456789abcdef0123456789abcdef01234567";
        const Challenge = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";
        const Page = "https://mac.example.ts.net:8443";
        const calls = [];          // each request: method, path, body
        const held = [];           // { method, path, go }: requests that wait for go()
        let holds = () => false;   // which requests wait
        let offline = false;
        let mode = "several";      // "several", "old" (no list of machines) or "local"
        let olderWorkerAt = null;
        let olderPageAt = null;
        let pairing = null;
        let said;                  // a fixed answer of /api/connection in place of the built one
        let fleet = [];            // the paired machines

        const root0 = () => ({ path: "/Users/me/root", knownProjects: ["Anvil"], projects: null, knownModes: ["quality"],
          reviewerMode: null, autoReviewTrusted: false, autoMergeTrusted: false, effectiveMode: "quality" });
        const pull = (project, more) => ({ root: "claude", project, number: 7, title: "Title of " + project, author: "me",
          trusted: true, headSha: Head, url: "https://github.com/me/" + project + "/pull/7", waiting: null,
          actions: ["review", "merge"], ...more });
        const machine = (id, name, project, more) => ({ id, name, connected: true, hasState: true,
          lastConnectedAt: "2026-12-28T10:00:00Z", prs: [pull(project)], off: "off", refuse: {},
          settings: { enabled: true, claudePath: "/usr/bin/claude", pollMinutes: 5, quietMinutes: 5, maxBudgetUsd: 5,
            brakeFiveHourPercent: 60, brakeSevenDayPercent: 80, brakeFiveHourUsd: 40, brakeSevenDayUsd: 200,
            brakeRunsPerHour: 6, roots: { claude: root0(), game: root0() } },
          devices: { address: Page, unreadable: false, devices: [], requestExpiresAt: null }, ...more });
        const reply = (status, body) => ({ status, ok: status >= 200 && status < 300,
          json: async () => JSON.parse(JSON.stringify(body)), text: async () => JSON.stringify(body) });
        const refusal = (status, error, more) => reply(status, { error, ...more });

        function connection() {
          if (said !== undefined) { return said; }
          if (mode === "local") { return { remote: false, olderWorkerAt, olderPageAt }; }
          const last = fleet[0];
          const answer = { remote: true, connected: Boolean(last) && last.connected, name: last ? last.name : null,
            lastConnectedAt: last ? last.lastConnectedAt : null, hasState: Boolean(last) && last.hasState, pairing };
          return mode === "old" ? answer : { ...answer, olderWorkerAt, olderPageAt, workers: fleet.map(one => ({
            id: one.id, name: one.name, connected: one.connected, lastConnectedAt: one.lastConnectedAt,
            hasState: one.hasState })) };
        }

        function answer(method, path, body) {
          const [route, query] = path.split("?");
          if (route === "/api/connection") { return reply(200, connection()); }
          if (route === "/api/update") {
            return reply(200, { current: "0.7.0", autoUpdate: true, channel: "stable", updateInterval: 60 });
          }
          if (route === "/api/update-result") { return reply(200, { state: "missing", lastCheck: null }); }
          if (route === "/api/workers/off") {
            fleet.filter(one => one.off === "off").forEach(one => { one.settings.enabled = false; });
            return reply(200, { workers: fleet.map(one => ({ id: one.id, name: one.name, result: one.off })) });
          }
          if (route === "/api/workers/remove") {
            const gone = fleet.find(one => one.id === body.worker);
            if (!gone) { return refusal(404, "unknown_worker"); }
            fleet = fleet.filter(one => one !== gone);
            return reply(200, { id: gone.id });
          }
          if (query !== undefined && !/^worker=[0-9a-f]{64}$/.test(query)) { return refusal(404, "unknown_worker"); }
          if (query === undefined && fleet.length > 1) { return refusal(400, "worker_required"); }
          const one = query === undefined ? fleet[0] : fleet.find(paired => paired.id === query.slice(7));
          if (!one) { return query === undefined ? refusal(503, "worker_not_running") : refusal(404, "unknown_worker"); }
          const refused = one.refuse[method + " " + route];
          if (refused) { return refusal(...refused); }
          if (route === "/api/waiting-taps") { return reply(200, { taps: one.waitingTaps || [] }); }
          if (!one.connected && body && body.waiting) {
            const action = route.endsWith("/merge") ? "merge" : body.consent ? "consent" : "review";
            one.waitingTaps = [...(one.waitingTaps || []), { root: body.root, project: body.project,
              number: body.number, action, commit: body.headSha, tappedAt: body.waiting.tappedAt,
              expiresAt: new Date(Date.parse(body.waiting.tappedAt) + 86_400_000).toISOString(),
              state: "waiting", error: null }];
            return reply(202, { waiting: true });
          }
          // What the worker last said, for a machine with signsWaiting.
          if (!one.connected && one.signsWaiting && route === "/api/prs/challenge") {
            return reply(200, { waiting: true, address: one.devices.address,
              machine: "00112233-4455-6677-8899-aabbccddeeff", credentials: ["AwQF"] });
          }
          if (method === "GET" ? !one.hasState : !one.connected) { return refusal(503, "worker_not_running"); }
          switch (method + " " + route) {
            case "GET /api/prs": return reply(200, { prs: one.prs, ...one.answer });
            case "GET /api/status": return reply(200, { brake: { holding: false }, login: { state: "ok" }, skipped: [],
              rootPolls: {}, rootErrors: {}, lastPoll: null, lastError: null });
            case "GET /api/limits": return reply(200, { headline: { state: one.settings.enabled ? "ready" : "off" },
              brakes: [], blockers: [] });
            case "GET /api/settings": return reply(200, one.settings);
            case "POST /api/settings":
              // Signed, or on the machine's own page, it saves the change; it doesn't check the signature.
              if (body.faceId || mode === "local") {
                const { roots, ...shared } = body.faceId ? JSON.parse(body.change) : body;
                Object.assign(one.settings, shared);
                Object.entries(roots || {}).forEach(([kind, root]) => Object.assign(one.settings.roots[kind], root));
                return reply(200, one.settings);
              }
              if (Object.keys(body).length !== 1 || body.enabled !== false) { return refusal(409, "remote_settings"); }
              one.settings.enabled = false;
              return reply(200, one.settings);
            case "POST /api/prs/review": case "POST /api/prs/merge": case "POST /api/prs/cancel": return reply(202, {});
            case "POST /api/prs/challenge":
              return reply(200, { challenge: Challenge, address: one.devices.address,
                machine: "00112233-4455-6677-8899-aabbccddeeff", credentials: ["AwQF"] });
            case "GET /api/devices": return reply(200, one.devices);
            case "POST /api/devices/start":
              return reply(200, { challenge: Challenge, address: one.devices.address, host: "mac.example.ts.net",
                machine: one.name, registered: one.registered || [] });
            case "POST /api/devices/register":
              one.devices.requestExpiresAt = "2026-12-28T12:05:00Z";
              return reply(200, { requestExpiresAt: one.devices.requestExpiresAt });
            default: throw new Error("The stand-in has no answer for " + method + " " + path);
          }
        }

        async function serve(path, options) {
          const method = options.method || "GET";
          const body = options.body === undefined ? null : JSON.parse(options.body);
          calls.push({ method, path, body: options.body === undefined ? "" : options.body });
          if (offline) { throw new TypeError("offline"); }
          if (holds(method, path)) {
            await new Promise(go => {
              const one = { method, path, go: () => { held.splice(held.indexOf(one), 1); go(); } };
              held.push(one);
            });
          }
          return answer(method, path, body);
        }

        // --- what a test does and sees ---

        const $ = (id) => document.getElementById(id);
        const settle = () => new Promise(done => later(done));
        const shown = (node) => node === null || !isShown(node) ? "" : node.childNodes.map(child =>
          child instanceof Text ? child.text : shown(child)).filter(text => text !== "").join("|");
        const loaded = async () => {
          await settle();
          if (shown($("home")).includes("Loading…")) { throw new Error("Still loading: " + shown($("home"))); }
        };
        const blocks = () => $("machines").children;
        const inside = (node, name) => node.querySelector("." + name);
        const button = (node, label) => {
          const found = node.all().filter(one => one.tag === "button" && one.textContent.startsWith(label));
          if (found.length !== 1) { throw new Error(found.length + " buttons start with " + label); }
          return found[0];
        };
        const use = async (node, type) => {
          if (!isShown(node) || node.disabled) { throw new Error("Nobody can use " + (node.id || node.textContent)); }
          node.focus();
          node.fire(type);
          await settle();
        };
        const click = (node) => use(node, "click");
        const flip = (node, on) => { node.checked = on; return use(node, "change"); };
        const pick = (node, value) => { node.value = value; return use(node, "change"); };
        const pass = async (seconds) => {
          const end = now + seconds * 1000;
          for (;;) {
            const next = [...timers].filter(([, timer]) => timer.at <= end).sort((a, b) => a[1].at - b[1].at)[0];
            if (!next) { break; }
            const [id, timer] = next;
            now = timer.at;
            if (timer.every) { timer.at += timer.every; } else { timers.delete(id); }
            timer.act();
            await settle();
          }
          now = end;
        };
        const posts = () => calls.filter(call => call.method === "POST")
          .map(call => call.path.replace(Laptop, "laptop").replace(Studio, "studio") + " " + call.body);

        """;
}
