module UplinkAutoSwitch.Windows.Tests.ComLateTests

open System
open System.Runtime.InteropServices
open Xunit
open UplinkAutoSwitch.Windows
open UplinkAutoSwitch.Windows.Tests.Support

// The late-bound helpers are exercised on Scripting.Dictionary: an in-process COM object that
// lives in memory only. HNetCfg.HNetShare itself answers "access denied" to this process.

let private withDictionary (body: obj -> unit) : unit =
    onSta (fun () ->
        let dictionary = ComLate.create "Scripting.Dictionary"

        try
            ComLate.call dictionary "Add" [ box "a"; box 1 ] |> ignore
            ComLate.call dictionary "Add" [ box "b"; box "two" ] |> ignore
            body dictionary
        finally
            ComLate.release dictionary)

[<Fact>]
let ``a property, a property with an argument and a method are reached by name`` () =
    withDictionary (fun dictionary ->
        Assert.True(Marshal.IsComObject dictionary)
        Assert.Equal(2, Convert.ToInt32(ComLate.get dictionary "Count"))
        Assert.Equal(1, Convert.ToInt32(ComLate.getWith dictionary "Item" [ box "a" ]))
        Assert.Equal("two", string (ComLate.getWith dictionary "Item" [ box "b" ]))
        Assert.False(Convert.ToBoolean(ComLate.call dictionary "Exists" [ box "zz" ]))
        Assert.True(Convert.ToBoolean(ComLate.call dictionary "Exists" [ box "a" ])))

[<Fact>]
let ``every item of a COM collection is visited, in order`` () =
    withDictionary (fun dictionary ->
        let seen = ResizeArray<string>()
        ComLate.iterate dictionary (fun key -> seen.Add(string key))
        Assert.Equal<string list>([ "a"; "b" ], List.ofSeq seen)
        // The collection can be enumerated again: the first enumerator was released, not the collection.
        seen.Clear()
        ComLate.iterate dictionary (fun key -> seen.Add(string key))
        Assert.Equal(2, seen.Count))

[<Fact>]
let ``a collection asked for its enumerator through _NewEnum gives the same items in the same order`` () =
    // The route taken for a collection that the runtime does not see as enumerable, taken here on
    // purpose: on the COM object of the service only one of the two routes can be the right one,
    // and which one is known only as SYSTEM.
    withDictionary (fun dictionary ->
        let seen = ResizeArray<string>()
        ComLate.drain (ComLate.newEnum dictionary) (fun key -> seen.Add(string key))
        Assert.Equal<string list>([ "a"; "b" ], List.ofSeq seen)
        // The enumerator was released, not the collection.
        Assert.Equal(2, Convert.ToInt32(ComLate.get dictionary "Count"))
        // The usual route gives the same.
        seen.Clear()
        ComLate.drain (ComLate.enumerator dictionary) (fun key -> seen.Add(string key))
        Assert.Equal<string list>([ "a"; "b" ], List.ofSeq seen))

[<Fact>]
let ``a COM object that is not a collection cannot be enumerated, and the failure carries the HRESULT`` () =
    // Scripting.FileSystemObject: the runtime does not see it as enumerable, so it is asked for
    // _NewEnum, which it does not have. It lives in memory only and nothing is done with it.
    onSta (fun () ->
        let notACollection = ComLate.create "Scripting.FileSystemObject"

        try
            let failure =
                Assert.ThrowsAny<exn>(fun () -> ComLate.iterate notACollection (fun _ -> failwith "nothing to visit"))

            // DISP_E_MEMBERNOTFOUND
            Assert.Equal(0x80020003 |> int, Errors.hresult failure)
            Assert.StartsWith("COMException 0x80020003:", Errors.describe failure)
        finally
            ComLate.release notACollection)

[<Fact>]
let ``a managed collection is enumerated as it is, and what is not a collection at all is refused`` () =
    let seen = ResizeArray<int>()
    ComLate.iterate (box (ResizeArray<obj>([ box 1; box 2; box 3 ]))) (fun item -> seen.Add(unbox<int> item))
    Assert.Equal<int list>([ 1; 2; 3 ], List.ofSeq seen)
    Assert.ThrowsAny<exn>(fun () -> ComLate.iterate (box 5) ignore) |> ignore
    Assert.ThrowsAny<exn>(fun () -> ComLate.iterate null ignore) |> ignore

[<Fact>]
let ``a failure inside the visit leaves the collection usable`` () =
    withDictionary (fun dictionary ->
        let failure =
            Assert.Throws<InvalidOperationException>(fun () ->
                ComLate.iterate dictionary (fun _ -> raise (InvalidOperationException "stop")))

        Assert.Equal("stop", failure.Message)
        Assert.Equal(2, Convert.ToInt32(ComLate.get dictionary "Count")))

[<Fact>]
let ``a COM object can be handed back as an argument, as a connection is to NetConnectionProps`` () =
    withDictionary (fun dictionary ->
        let other = ComLate.create "Scripting.Dictionary"

        try
            ComLate.call dictionary "Add" [ other; box "the other one" ] |> ignore
            Assert.Equal("the other one", string (ComLate.getWith dictionary "Item" [ other ]))
        finally
            ComLate.release other)

[<Fact>]
let ``a call that fails is described with the type of the exception and the HRESULT of the call`` () =
    withDictionary (fun dictionary ->
        // Adding a key twice fails inside the object: the failure arrives wrapped by reflection.
        let failure =
            Assert.ThrowsAny<exn>(fun () -> ComLate.call dictionary "Add" [ box "a"; box 2 ] |> ignore)

        Assert.Equal(0x800A01C9 |> int, Errors.hresult failure)
        Assert.StartsWith("COMException 0x800A01C9:", Errors.describe failure))

[<Fact>]
let ``a member that does not exist is described with DISP_E_UNKNOWNNAME`` () =
    withDictionary (fun dictionary ->
        let failure =
            Assert.ThrowsAny<exn>(fun () -> ComLate.get dictionary "NoSuchMember" |> ignore)

        Assert.Equal(0x80020006 |> int, Errors.hresult failure)
        Assert.StartsWith("COMException 0x80020006:", Errors.describe failure))

[<Fact>]
let ``a class that is not registered says so`` () =
    onSta (fun () ->
        let failure =
            Assert.ThrowsAny<exn>(fun () -> ComLate.create "UplinkAutoSwitch.No.Such.Class" |> ignore)

        Assert.Contains("COM class 'UplinkAutoSwitch.No.Such.Class' is not registered", failure.Message))

[<Fact>]
let ``a released object cannot be used any more, and releasing again does nothing`` () =
    onSta (fun () ->
        let dictionary = ComLate.create "Scripting.Dictionary"
        ComLate.release dictionary

        let failure =
            Assert.ThrowsAny<exn>(fun () -> ComLate.get dictionary "Count" |> ignore)

        Assert.IsType<InvalidComObjectException>(Errors.unwrap failure) |> ignore
        ComLate.release dictionary)

[<Fact>]
let ``releasing nothing, or something that is not a COM object, does nothing`` () =
    ComLate.release null
    ComLate.release (box "text")
    ComLate.release (box 5)

[<Fact>]
let ``the helpers work on a thread that is not STA too`` () =
    within 60.0 (fun () ->
        let dictionary = ComLate.create "Scripting.Dictionary"

        try
            ComLate.call dictionary "Add" [ box "k"; box "v" ] |> ignore
            Assert.Equal("v", string (ComLate.getWith dictionary "Item" [ box "k" ]))
        finally
            ComLate.release dictionary)
