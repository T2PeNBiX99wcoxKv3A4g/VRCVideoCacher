import { lib } from "./lib.mjs";

function require(name) {
  const result = (lib?.lib ?? lib)[name];
  if (!result) {
    throw `Missing library: ${name}`;
  }
  return result;
}

if (typeof structuredClone !== "function") {
  function structuredClone(x) { return JSON.parse(JSON.stringify(x)); }
}

//__YT_SOLVER_CORE__

let input = "";
if (typeof globalThis.__JSC_INPUT__ === "string") {
  input = globalThis.__JSC_INPUT__;
} else if (typeof Deno !== "undefined") {
  const chunks = [];
  for await (const chunk of Deno.stdin.readable) chunks.push(chunk);
  const total = chunks.reduce((sum, chunk) => sum + chunk.length, 0);
  const buffer = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    buffer.set(chunk, offset);
    offset += chunk.length;
  }
  input = new TextDecoder().decode(buffer);
} else {
  const fs = await import("node:fs");
  input = fs.readFileSync(0, "utf8");
}

const output = JSON.stringify(jsc.default(JSON.parse(input)));
if (typeof globalThis.__JSC_EMIT__ === "function") {
  globalThis.__JSC_EMIT__(output);
} else {
  console.log(output);
}
