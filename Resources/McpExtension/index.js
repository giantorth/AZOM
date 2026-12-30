// Connects Claude Desktop to AZOM's local MCP server: messages arrive on stdin, one JSON
// object per line, and go to the server as HTTP requests. The address is read from the file
// AZOM keeps. AZOM itself answers the first call with the code the user has to enter.
"use strict";
const fs = require("fs");
const http = require("http");
const path = require("path");
const readline = require("readline");

const OFFLINE = JSON.parse(fs.readFileSync(path.join(__dirname, "offline.json"), "utf8"));
const META = "io.modelcontextprotocol/protocolVersion";
const NOT_RUNNING = "AZOM can't be reached. Tell the user to open SimHub, click AZOM in its left menu (the main AZOM tab, not the page of a device), go to Help > AI tool support and turn on Local apps.";

const say = (message) => process.stdout.write(JSON.stringify(message) + "\n");

// Read for every message: AZOM makes a new key when the user disconnects this app.
function address() {
  const base = process.env.LOCALAPPDATA;
  if (!base) throw new Error("LOCALAPPDATA is not set");
  const { port, desktopKey } = JSON.parse(fs.readFileSync(path.join(base, "MozaSimHubPlugin", "mcp.json"), "utf8"));
  return { port, path: "/mcp/" + desktopKey };
}

function headerValue(text) {
  return /^[\x21-\x7e]([\x20-\x7e]*[\x21-\x7e])?$/.test(text) && !text.startsWith("=?base64?")
    ? text : "=?base64?" + Buffer.from(text, "utf8").toString("base64") + "?=";
}

function headers(message, length) {
  const h = { "Content-Type": "application/json", "Content-Length": length, Accept: "application/json, text/event-stream" };
  const params = message.params || {};
  const version = params._meta && params._meta[META];
  if (typeof version === "string") {
    h["MCP-Protocol-Version"] = version;
    h["Mcp-Method"] = message.method;
    const name = message.method === "resources/read" ? params.uri : params.name;
    if (typeof name === "string") h["Mcp-Name"] = headerValue(name);
  }
  return h;
}

function send(message) {
  return new Promise((resolve, reject) => {
    const body = Buffer.from(JSON.stringify(message), "utf8");
    const req = http.request(
      { host: "127.0.0.1", ...address(), method: "POST", headers: headers(message, body.length), timeout: 60000 },
      (res) => {
        const parts = [];
        res.on("data", (d) => parts.push(d));
        res.on("error", reject);
        res.on("end", () => {
          if (res.statusCode === 202) return resolve(null);
          try { resolve(JSON.parse(Buffer.concat(parts).toString("utf8"))); }
          catch { reject(new Error("HTTP " + res.statusCode)); }
        });
      });
    req.on("timeout", () => req.destroy(new Error("timeout")));
    req.on("error", reject);
    req.end(body);
  });
}

// Claude Desktop often starts before SimHub: it still gets the tool list, and a call says what to do.
function offline(message) {
  const { id, method, params } = message;
  const modern = Boolean(params && params._meta && params._meta[META]);
  const reply = (result) => ({ jsonrpc: "2.0", id, result: modern ? { resultType: "complete", ...result } : result });
  if (method === "ping") return reply({});
  if (method === "tools/call") return reply({ content: [{ type: "text", text: NOT_RUNNING }], isError: true });
  if (method === "initialize") {
    const asked = params && params.protocolVersion;
    const known = OFFLINE.versions.includes(asked) ? { protocolVersion: asked } : {};
    return reply({ ...OFFLINE.results.initialize, ...known });
  }
  if (method === "server/discover" && !modern) return { jsonrpc: "2.0", id, error: { code: -32601, message: "Method not found" } };
  const kept = OFFLINE.results[method];
  if (kept) return reply(modern ? { ttlMs: 0, cacheScope: "private", ...kept } : kept);
  return { jsonrpc: "2.0", id, error: { code: -32603, message: NOT_RUNNING } };
}

async function handle(line) {
  let message;
  try { message = JSON.parse(line); }
  catch { return say({ jsonrpc: "2.0", id: null, error: { code: -32700, message: "Parse error" } }); }
  const wantsReply = Array.isArray(message) || (message && message.id !== undefined && message.method !== undefined);
  try {
    const answer = await send(message);
    if (answer && wantsReply) say(answer);
  } catch (error) {
    console.error("AZOM: " + error.message);
    if (!wantsReply) return;
    say(Array.isArray(message) ? message.filter((m) => m.id !== undefined).map(offline) : offline(message));
  }
}

readline.createInterface({ input: process.stdin }).on("line", (line) => { if (line.trim()) handle(line); });
