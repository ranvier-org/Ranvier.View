import { readFileSync } from "node:fs";
import { brotliCompressSync, gzipSync } from "node:zlib";

const bytes = readFileSync(process.argv[2]);
console.log(JSON.stringify([bytes.length, gzipSync(bytes, { level: 9 }).length, brotliCompressSync(bytes).length]));
