// etch code mode: sandbox runner. Deno child of etch, Pyodide (CPython on WebAssembly) inside.
// Started by etch_code.py as: deno run --no-prompt --no-config --allow-read=<pyodide dir>[,<snapshot>] runner.mjs <pyodide dir>
//   [--snapshot <file>]   start from a Pyodide memory snapshot (taken right after load, before any user code)
//   [--make-snapshot <file>]  (with --allow-write=<file> only) load, write the snapshot, exit; never runs user code
// No --allow-net / --allow-run / --allow-write / --allow-env: Deno refuses those effects even if a script reaches the JS side.
// Protocol: one JSON object per line. host -> runner: {"op":"setup","prelude","surface","reference","discovery"} once,
// written when the runner starts (before it is handed out; the large reference ships once per runner), then
// {"op":"run","script","state"?,"skills"?} | {"op":"exit"} (state: JSON text of a REPL session, absent = stateless run; skills: JSON text name -> doc of the saved skills). Setup answers nothing (a failed setup fails the run).
// runner -> host: {"op":"ready","ms"} once, {"op":"call","name","params"} per proxied call (host answers one line),
// {"op":"done","ms","result","stdout","error"} per run.
const D = Deno;
const enc = new TextEncoder();
const dec = new TextDecoder();
let pending = new Uint8Array(0);

// Chunks are joined once per line (a session state line can be megabytes; re-merging per chunk was quadratic).
function readLineSync() {
  let i = pending.indexOf(10);
  if (i >= 0) {
    const line = dec.decode(pending.subarray(0, i));
    pending = pending.slice(i + 1);
    return line;
  }
  const chunks = [pending];
  let total = pending.length;
  for (;;) {
    const buf = new Uint8Array(1 << 20);
    const n = D.stdin.readSync(buf);
    if (n === null || n === 0) throw new Error("host closed stdin");
    const part = buf.subarray(0, n);
    chunks.push(part);
    total += n;
    i = part.indexOf(10);
    if (i >= 0) break;
  }
  const all = new Uint8Array(total);
  let off = 0;
  for (const c of chunks) { all.set(c, off); off += c.length; }
  const end = all.indexOf(10, total - chunks[chunks.length - 1].length);
  pending = all.slice(end + 1);
  return dec.decode(all.subarray(0, end));
}

function send(obj) {
  const bytes = enc.encode(JSON.stringify(obj) + "\n");
  let off = 0;
  while (off < bytes.length) off += D.stdout.writeSync(bytes.subarray(off));
}

const indexURL = D.args[0].endsWith("/") ? D.args[0] : D.args[0] + "/";
const t0 = performance.now();
const { loadPyodide } = await import(new URL("pyodide.mjs", "file://" + indexURL).href);
const flag = D.args[1];
const file = D.args[2];
const opts = { indexURL, stdout: () => {}, stderr: () => {} };
if (flag === "--make-snapshot") opts._makeSnapshot = true;
if (flag === "--snapshot") opts._loadSnapshot = D.readFileSync(file);
const py = await loadPyodide(opts);
if (flag === "--make-snapshot") {
  const snap = py.makeMemorySnapshot();
  D.writeFileSync(file, snap);
  send({ op: "snapshot", bytes: snap.length, ms: Math.round(performance.now() - t0), runtime: "pyodide " + py.version });
  D.exit(0);
}
// Scripts can reach JS (and the Deno namespace) through the `js` module; Pyodide needs `Deno` at run time, so it stays.
// The boundary is the permission set above (probe 2026-12-09: Deno file reads outside the dist dir, Deno.Command and
// network are refused). A script can still write protocol lines itself: the host counts, checks and authorizes every call.
const hostCall = (req) => {
  send({ op: "call", ...JSON.parse(req) });
  return readLineSync();
};
send({ op: "ready", ms: Math.round(performance.now() - t0),
       runtime: "pyodide " + py.version + (flag === "--snapshot" ? " (snapshot)" : "") });

let g = null;          // the prelude's globals after setup (etch_api built); one-use runner, so never shared
let setupError = null;
for (;;) {
  let line;
  try { line = readLineSync(); } catch { break; }
  const msg = JSON.parse(line);
  if (msg.op === "setup" && g === null && setupError === null) {
    g = py.toPy({});
    try {
      g.set("__etch_msg", line);
      g.set("__etch_host_call", hostCall);
      py.runPython(msg.prelude, { globals: g });
    } catch (e) {
      setupError = String(e).slice(0, 2000);
    }
    continue;
  }
  if (msg.op !== "run") break;
  const t = performance.now();
  if (g === null || setupError !== null) {
    send({ op: "done", ms: 0, error: { type: "SandboxError", message: "runner setup failed: " + (setupError || "no setup") } });
    continue;
  }
  try {
    g.set("__etch_script", msg.script);
    g.set("__etch_state", msg.state === undefined || msg.state === null ? null : msg.state);
    g.set("__etch_skills", typeof msg.skills === "string" ? msg.skills : null);
    const out = py.runPython("_run(__etch_script, __etch_state, __etch_skills)", { globals: g });
    send({ op: "done", ms: Math.round(performance.now() - t), ...JSON.parse(out) });
  } catch (e) {
    send({ op: "done", ms: Math.round(performance.now() - t), error: { type: "SandboxError", message: String(e).slice(0, 2000) } });
  }
}
