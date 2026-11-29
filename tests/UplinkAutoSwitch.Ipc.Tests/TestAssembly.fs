/// How xunit runs the tests of this assembly.
module UplinkAutoSwitch.Ipc.Tests.TestAssembly

open Xunit

// One test at a time. The tests measure how quickly the server reacts and several start Windows
// PowerShell processes: run side by side they would only disturb each other's timing on a
// computer that is busy with other work. What has to happen at the same time happens inside a
// test (many clients, slow requests on several connections).
[<assembly: CollectionBehavior(DisableTestParallelization = true)>]
do ()
