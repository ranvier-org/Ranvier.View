// The checks of SessionChecks.fs compiled by Fable: each case throws when its check fails.
import test from "node:test";
import { cases } from "./generated/tests/Ranvier.View.Preview.Tests/SessionChecks.js";

for (const [name, run] of cases) test(name, () => run());
