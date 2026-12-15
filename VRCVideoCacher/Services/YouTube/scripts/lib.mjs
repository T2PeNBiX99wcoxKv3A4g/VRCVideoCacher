// Runtime-agnostic local solver library: bundles the parser/generator as local ES modules
// so Deno, Node and Bun can run the solver without npm imports, node_modules or network access.
import { parse } from "./meriyah.mjs";
import { generate } from "./astring.mjs";

var lib = {
  meriyah: { parse },
  astring: { generate }
};

export { lib };
