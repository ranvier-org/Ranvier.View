module Ranvier.View.Preview.Tests.SessionTests

open Expecto

[<Tests>]
let tests =
    testList "session" [ for name, run in SessionChecks.cases -> testCase name run ]
