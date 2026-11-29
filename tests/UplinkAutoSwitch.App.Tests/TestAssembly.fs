/// How xunit runs the tests of this assembly.
module UplinkAutoSwitch.App.Tests.TestAssembly

open Xunit

// One test at a time. Several tests serve a named pipe, start the built executable as a child
// process or measure how long something takes: run side by side on a computer that is busy
// with other work they would only disturb each other's timing.
[<assembly: CollectionBehavior(DisableTestParallelization = true)>]
do ()
