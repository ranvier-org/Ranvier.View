// The checks of FrameChecks.fs compiled by Fable: each case throws when its check fails.
import test from "node:test";
import { cases } from "./generated/FrameChecks.js";

for (const [name, run] of cases) test(name, () => run());
