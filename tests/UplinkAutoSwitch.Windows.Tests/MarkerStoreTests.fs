[<Xunit.Collection(UplinkAutoSwitch.Windows.Tests.Support.RegistryCollection)>]
module UplinkAutoSwitch.Windows.Tests.MarkerStoreTests

open System
open System.IO
open Microsoft.Win32
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Windows
open UplinkAutoSwitch.Windows.Tests.Support

// Every test works on a key of its own, HKCU\Software\UplinkAutoSwitch.Tests\<guid>, which only
// the store creates (volatile) and which is deleted when the test ends. Nothing else is written.
// Keys that exist already (HKCU\Software, HKCU\Volatile Environment, HKLM\SOFTWARE and keys of
// Windows below it) are only opened for reading.

let private store (key: TestKey) : MarkerStore = MarkerStore(key.Hive, key.Path)

[<Fact>]
let ``a marker that was never set reads as nothing, and reading creates no key`` () =
    use key = new TestKey()
    Assert.Equal(Ok None, (store key).Get MarkerNames.BootHandled)
    Assert.False(key.Exists())

[<Fact>]
let ``a marker that is set reads back, and removing it makes it nothing again`` () =
    use key = new TestKey()
    let markers = store key
    Assert.Equal(Ok(), markers.Set(MarkerNames.ShutdownConfirmedAt, "12345.678"))
    Assert.Equal(Ok(Some "12345.678"), markers.Get MarkerNames.ShutdownConfirmedAt)
    Assert.Equal(Ok(), markers.Remove MarkerNames.ShutdownConfirmedAt)
    Assert.Equal(Ok None, markers.Get MarkerNames.ShutdownConfirmedAt)

[<Fact>]
let ``setting a marker again replaces its value`` () =
    use key = new TestKey()
    let markers = store key
    Assert.Equal(Ok(), markers.Set(MarkerNames.ShutdownConfirmedAt, "1"))
    Assert.Equal(Ok(), markers.Set(MarkerNames.ShutdownConfirmedAt, "2"))
    Assert.Equal(Ok(Some "2"), markers.Get MarkerNames.ShutdownConfirmedAt)

[<Fact>]
let ``markers do not disturb one another`` () =
    use key = new TestKey()
    let markers = store key
    Assert.Equal(Ok(), markers.Set(MarkerNames.ManualOff, "1"))
    Assert.Equal(Ok(), markers.Set(MarkerNames.Paused, "yes"))
    Assert.Equal(Ok(), markers.Remove MarkerNames.ManualOff)
    Assert.Equal(Ok None, markers.Get MarkerNames.ManualOff)
    Assert.Equal(Ok(Some "yes"), markers.Get MarkerNames.Paused)
    Assert.Equal(Ok None, markers.Get MarkerNames.BootHandled)

[<Fact>]
let ``a value survives a second store, as it survives a restart of the service`` () =
    use key = new TestKey()
    Assert.Equal(Ok(), (store key).Set(MarkerNames.ShutdownConfirmedAt, "4242.5"))
    let afterRestart = store key
    Assert.Equal(Ok(Some "4242.5"), afterRestart.Get MarkerNames.ShutdownConfirmedAt)
    Assert.Equal(Ok(), afterRestart.Remove MarkerNames.ShutdownConfirmedAt)
    Assert.Equal(Ok None, (store key).Get MarkerNames.ShutdownConfirmedAt)

[<Fact>]
let ``the key the store creates is volatile`` () =
    // How it is checked, in two independent ways.
    //
    // 1. Windows is asked for the flags of the open key (NtQueryKey, KeyFlagsInformation): the
    //    lowest bit of KeyFlags is set for a key created with REG_OPTION_VOLATILE. This is
    //    KeyFlags.isVolatile, the proof the store itself uses. The tests further down show that
    //    the same call answers "no" for HKCU\Software and "yes" for HKCU\Volatile Environment.
    //
    // 2. Windows does not allow an ordinary subkey under a volatile key. Asking for one must fail
    //    with ERROR_CHILD_MUST_BE_VOLATILE (1021, "Cannot create a stable subkey under a volatile
    //    parent key.") and create nothing. Under an ordinary key the same call would simply
    //    create the subkey.
    use key = new TestKey()
    Assert.Equal(Ok(), (store key).Set(MarkerNames.BootHandled, "1"))

    (use readOnly = key.OpenReadOnly()
     Assert.NotNull readOnly
     Assert.Equal(Ok true, KeyFlags.isVolatile readOnly))

    use opened = key.OpenWritable()
    Assert.NotNull opened
    Assert.Equal(Ok true, KeyFlags.isVolatile opened)

    let failure =
        Assert.Throws<IOException>(fun () ->
            opened.CreateSubKey("an-ordinary-subkey", true, RegistryOptions.None) |> ignore)

    Assert.Equal(1021, failure.HResult &&& 0xFFFF)
    Assert.Equal(0, opened.SubKeyCount)

    // A volatile subkey, by contrast, is accepted: the refusal above is about volatility.
    (use child = opened.CreateSubKey("a-volatile-subkey", true, RegistryOptions.Volatile)
     Assert.NotNull child
     Assert.Equal(Ok true, KeyFlags.isVolatile child))

    Assert.Equal(1, opened.SubKeyCount)

[<Fact>]
let ``the parent the store creates on the way is volatile too, so nothing of a test outlives a restart of Windows`` () =
    use key = new TestKey()
    Assert.Equal(Ok(), (store key).Set(MarkerNames.BootHandled, "1"))
    use parent = Registry.CurrentUser.OpenSubKey(TestKey.ParentPath, false)
    Assert.NotNull parent
    Assert.Equal(Ok true, KeyFlags.isVolatile parent)

[<Fact>]
let ``the proof answers no for an ordinary key that exists already`` () =
    // HKCU\Software is only opened for reading.
    use ordinary = Registry.CurrentUser.OpenSubKey("Software", false)
    Assert.NotNull ordinary
    Assert.Equal(Ok false, KeyFlags.isVolatile ordinary)

[<Fact>]
let ``the proof answers yes for a volatile key that Windows itself created`` () =
    // Windows creates HKCU\Volatile Environment, volatile, at every logon. It is only read.
    use created = Registry.CurrentUser.OpenSubKey("Volatile Environment", false)

    if not (isNull created) then
        Assert.Equal(Ok true, KeyFlags.isVolatile created)

[<Fact>]
let ``in the hive of the service too, the proof answers no for an ordinary key and yes for a volatile one`` () =
    // HKLM is only read. HKLM\SOFTWARE and Winlogon are ordinary keys; below Winlogon, Windows
    // creates VolatileUserMgrKey, volatile, at every boot.
    use machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)

    (use ordinary = machine.OpenSubKey("SOFTWARE", false)
     Assert.NotNull ordinary
     Assert.Equal(Ok false, KeyFlags.isVolatile ordinary))

    (use winlogon = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", false)

     if not (isNull winlogon) then
         Assert.Equal(Ok false, KeyFlags.isVolatile winlogon))

    use created =
        machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\VolatileUserMgrKey", false)

    if not (isNull created) then
        Assert.Equal(Ok true, KeyFlags.isVolatile created)

[<Fact>]
let ``the proof gives an error, not an exception, for no key and for a key that was closed`` () =
    Assert.Equal(Error "no registry key", KeyFlags.isVolatile null)
    let closed = Registry.CurrentUser.OpenSubKey("Software", false)
    closed.Dispose()
    Assert.True(Result.isError (KeyFlags.isVolatile closed))

[<Fact>]
let ``a marker is not read from an ordinary key: its values would be those of an earlier boot`` () =
    // The store is pointed at HKCU\Software, which exists and is not volatile. Reading opens the
    // key for reading only, so nothing can be written whatever the store does.
    let misplaced = MarkerStore(RegistryHive.CurrentUser, "Software")

    Assert.Equal(
        Error
            "HKCU\\Software is not a volatile key: its values would outlive a restart of Windows. Delete the key: it is created again, volatile, at the next marker",
        misplaced.Get "UplinkAutoSwitch.Tests.NoSuchValue"
    )

[<Fact>]
let ``the value is a plain string value that other programs can read`` () =
    use key = new TestKey()
    Assert.Equal(Ok(), (store key).Set(MarkerNames.ShutdownConfirmedAt, "77.25"))
    use opened = key.OpenReadOnly()
    Assert.Equal(RegistryValueKind.String, opened.GetValueKind MarkerNames.ShutdownConfirmedAt)
    Assert.Equal("77.25", string (opened.GetValue MarkerNames.ShutdownConfirmedAt))

[<Fact>]
let ``a value of another kind, written by something else, is read as text`` () =
    use key = new TestKey()
    Assert.Equal(Ok(), (store key).Set(MarkerNames.Paused, "1"))

    (use opened = key.OpenWritable()
     opened.SetValue("Number", 42, RegistryValueKind.DWord))

    Assert.Equal(Ok(Some "42"), (store key).Get "Number")

[<Fact>]
let ``removing a marker that was never set is fine, with or without the key, and creates no key`` () =
    use key = new TestKey()
    let markers = store key
    Assert.Equal(Ok(), markers.Remove MarkerNames.Paused)
    Assert.False(key.Exists())
    Assert.Equal(Ok(), markers.Set(MarkerNames.ManualOff, "1"))
    Assert.Equal(Ok(), markers.Remove MarkerNames.Paused)
    Assert.Equal(Ok(Some "1"), markers.Get MarkerNames.ManualOff)

[<Theory>]
[<InlineData("")>]
[<InlineData("  ")>]
[<InlineData(null)>]
let ``a marker without a name is refused and nothing is created`` (name: string) =
    use key = new TestKey()
    let markers = store key
    Assert.Equal(Error "the marker name is empty", markers.Get name)
    Assert.Equal(Error "the marker name is empty", markers.Set(name, "1"))
    Assert.Equal(Error "the marker name is empty", markers.Remove name)
    Assert.False(key.Exists())

[<Theory>]
[<InlineData("")>]
[<InlineData("  ")>]
[<InlineData(null)>]
let ``a store without a path refuses everything: it would work on the root of the hive`` (path: string) =
    let markers = MarkerStore(RegistryHive.CurrentUser, path)
    Assert.Equal(Error "the path of the marker key is empty", markers.Get MarkerNames.Paused)
    Assert.Equal(Error "the path of the marker key is empty", markers.Set(MarkerNames.Paused, "1"))
    Assert.Equal(Error "the path of the marker key is empty", markers.Remove MarkerNames.Paused)

[<Fact>]
let ``a missing value is stored as an empty string`` () =
    use key = new TestKey()
    let markers = store key
    Assert.Equal(Ok(), markers.Set(MarkerNames.Paused, null))
    Assert.Equal(Ok(Some ""), markers.Get MarkerNames.Paused)

[<Fact>]
let ``on a key that is not volatile nothing is read, written or removed, and the key is left as it is`` () =
    use key = new TestKey()
    Assert.Equal(Ok(), (store key).Set(MarkerNames.Paused, "1"))

    // An ordinary key may not be created here, so the proof is told to answer "not volatile".
    let asked = Counter()

    let notVolatile (_: RegistryKey) : Result<bool, string> =
        asked.Increment()
        Ok false

    let markers = MarkerStore(key.Hive, key.Path, notVolatile)

    let expected =
        sprintf
            "HKCU\\%s is not a volatile key: its values would outlive a restart of Windows. Delete the key: it is created again, volatile, at the next marker"
            key.Path

    Assert.Equal(Error expected, markers.Get MarkerNames.Paused)
    Assert.Equal(Error expected, markers.Set(MarkerNames.ManualOff, "1"))
    Assert.Equal(Error expected, markers.Set(MarkerNames.Paused, "2"))
    Assert.Equal(Error expected, markers.Remove MarkerNames.Paused)
    Assert.Equal(4, asked.Value)
    // The key is as it was: the value is still there, unchanged, and nothing was added.
    Assert.True(key.Exists())
    Assert.Equal(Ok(Some "1"), (store key).Get MarkerNames.Paused)
    Assert.Equal(Ok None, (store key).Get MarkerNames.ManualOff)

[<Fact>]
let ``when the key cannot be proven volatile nothing is read, written or removed`` () =
    use key = new TestKey()
    Assert.Equal(Ok(), (store key).Set(MarkerNames.Paused, "1"))

    let undecided =
        MarkerStore(key.Hive, key.Path, (fun _ -> Error "NtQueryKey(KeyFlagsInformation) -> NTSTATUS 0xC0000022"))

    let expected =
        sprintf
            "cannot tell whether HKCU\\%s is volatile: NtQueryKey(KeyFlagsInformation) -> NTSTATUS 0xC0000022"
            key.Path

    Assert.Equal(Error expected, undecided.Get MarkerNames.Paused)
    Assert.Equal(Error expected, undecided.Set(MarkerNames.ManualOff, "1"))
    Assert.Equal(Error expected, undecided.Remove MarkerNames.Paused)
    Assert.Equal(Ok(Some "1"), (store key).Get MarkerNames.Paused)
    Assert.Equal(Ok None, (store key).Get MarkerNames.ManualOff)

[<Fact>]
let ``a proof that throws is an error of the store, not an exception`` () =
    use key = new TestKey()
    Assert.Equal(Ok(), (store key).Set(MarkerNames.Paused, "1"))
    let broken = MarkerStore(key.Hive, key.Path, (fun _ -> raise (InvalidOperationException "boom")))

    let expected =
        sprintf "cannot tell whether HKCU\\%s is volatile: InvalidOperationException 0x80131509: boom" key.Path

    Assert.Equal(Error expected, broken.Get MarkerNames.Paused)
    Assert.Equal(Error expected, broken.Set(MarkerNames.Paused, "2"))
    Assert.Equal(Error expected, broken.Remove MarkerNames.Paused)

[<Fact>]
let ``the key is proven at every operation: the store keeps no state`` () =
    use key = new TestKey()
    let asked = Counter()

    let proof (opened: RegistryKey) : Result<bool, string> =
        asked.Increment()
        KeyFlags.isVolatile opened

    let markers = MarkerStore(key.Hive, key.Path, proof)
    // No key yet: nothing to prove.
    Assert.Equal(Ok None, markers.Get MarkerNames.Paused)
    Assert.Equal(0, asked.Value)
    Assert.Equal(Ok(), markers.Set(MarkerNames.Paused, "1"))
    Assert.Equal(Ok(Some "1"), markers.Get MarkerNames.Paused)
    Assert.Equal(Ok(), markers.Remove MarkerNames.Paused)
    Assert.Equal(3, asked.Value)

[<Fact>]
let ``the key of the service is the volatile key of the design`` () =
    Assert.Equal(RegistryHive.LocalMachine, MarkerStore.ProductionHive)
    Assert.Equal(@"SOFTWARE\UplinkAutoSwitch\Volatile", MarkerStore.ProductionPath)

    Assert.Equal(
        @"HKLM\SOFTWARE\UplinkAutoSwitch\Volatile",
        MarkerStore(MarkerStore.ProductionHive, MarkerStore.ProductionPath).Location
    )

[<Fact>]
let ``the test key and its parent are gone when a test ends`` () =
    // A parent that is there before the test is what a killed test run left behind (it goes at
    // the next logoff, being volatile): then only the key of this test can be checked.
    let leftover = TestKey.ParentExists()

    let path =
        (use key = new TestKey()
         Assert.Equal(Ok(), (store key).Set(MarkerNames.Paused, "1"))
         Assert.True(key.Exists())
         Assert.True(TestKey.ParentExists())
         key.Path)

    use opened = Registry.CurrentUser.OpenSubKey path
    Assert.Null opened

    if not leftover then
        Assert.False(TestKey.ParentExists())
