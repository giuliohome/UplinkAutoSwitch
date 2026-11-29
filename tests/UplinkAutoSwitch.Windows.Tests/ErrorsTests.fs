module UplinkAutoSwitch.Windows.Tests.ErrorsTests

open System
open System.Reflection
open System.Runtime.InteropServices
open Xunit
open UplinkAutoSwitch.Windows
open UplinkAutoSwitch.Windows.Tests.Support

[<Fact>]
let ``describe gives the exception type, the HRESULT and the message`` () =
    let text = Errors.describe (UnauthorizedAccessException "Access is denied.")
    Assert.Equal("UnauthorizedAccessException 0x80070005: Access is denied.", text)

[<Fact>]
let ``describe looks through the wrapper that a late-bound call adds`` () =
    let inner = COMException("0x800A01C9", 0x800A01C9 |> int)
    let wrapped = TargetInvocationException("Exception has been thrown by the target of an invocation.", inner)
    Assert.Equal("COMException 0x800A01C9: 0x800A01C9", Errors.describe wrapped)
    Assert.Equal(0x800A01C9 |> int, Errors.hresult wrapped)
    Assert.Same(inner, Errors.unwrap wrapped)

[<Fact>]
let ``describe looks through nested wrappers and single task wrappers`` () =
    let inner = InvalidOperationException "boom"
    let nested = TargetInvocationException("outer", TargetInvocationException("middle", inner))
    Assert.Same(inner, Errors.unwrap nested)
    Assert.Same(inner, Errors.unwrap (AggregateException(inner :> exn)))

[<Fact>]
let ``a wrapper without an inner exception is described as it is`` () =
    let bare = TargetInvocationException("no inner", null)
    Assert.Same(bare, Errors.unwrap bare)
    Assert.StartsWith("TargetInvocationException 0x", Errors.describe bare)

[<Fact>]
let ``a message that spans lines is put on one line`` () =
    Assert.Equal("first second third", Errors.singleLine "first\r\nsecond\n\n  third  ")
    Assert.Equal("", Errors.singleLine null)
    Assert.Equal("Exception 0x80131500: one two", Errors.describe (Exception "one\r\ntwo"))

[<Fact>]
let ``describe never throws: an exception whose message cannot be read is described by its type`` () =
    // describe runs inside exception handlers, also on threads where an exception that escapes
    // would end the process.
    Assert.Equal("UnreadableException (its message cannot be read)", Errors.describe (UnreadableException()))

    Assert.Equal(
        "UnreadableException (its message cannot be read)",
        Errors.describe (TargetInvocationException("wrapped", UnreadableException()))
    )

    Assert.Equal("unknown failure", Errors.describe null)
