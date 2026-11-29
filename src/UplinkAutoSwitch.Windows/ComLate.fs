namespace UplinkAutoSwitch.Windows

open System
open System.Collections
open System.Globalization
open System.Reflection
open System.Runtime.InteropServices

/// Late-bound COM (IDispatch) through Type.InvokeMember on the runtime callable wrapper: what
/// PowerShell does for "$object.Member". A failed call throws; the exception is wrapped in
/// TargetInvocationException and its type depends on the HRESULT (see Errors.describe).
module ComLate =
    /// New-Object -ComObject progId
    let create (progId: string) : obj =
        let comType = Type.GetTypeFromProgID(progId, false)

        if isNull comType then
            failwithf "COM class '%s' is not registered" progId

        let instance = Activator.CreateInstance comType

        if isNull instance then
            failwithf "COM class '%s' gave no object" progId

        instance

    let private invoke (flags: BindingFlags) (target: obj) (name: string) (arguments: obj[]) : obj =
        if isNull target then
            nullArg "target"

        target.GetType().InvokeMember(name, flags, null, target, arguments, CultureInfo.InvariantCulture)

    /// $target.Name
    let get (target: obj) (name: string) : obj =
        invoke BindingFlags.GetProperty target name [||]

    /// $target.Name.Invoke(arguments): a property that takes arguments, such as
    /// NetConnectionProps(connection). BindingFlags.InvokeMethod does not reach it.
    let getWith (target: obj) (name: string) (arguments: obj list) : obj =
        invoke BindingFlags.GetProperty target name (List.toArray arguments)

    /// $target.Name(arguments)
    let call (target: obj) (name: string) (arguments: obj list) : obj =
        invoke BindingFlags.InvokeMethod target name (List.toArray arguments)

    /// Lets go of a COM object now instead of at some later garbage collection. Safe on null,
    /// on values that are not COM objects and on objects released before.
    let release (item: obj) : unit =
        try
            if not (isNull item) && Marshal.IsComObject item then
                Marshal.FinalReleaseComObject item |> ignore
        with _ ->
            ()

    /// The enumerator of a COM collection from its _NewEnum member (DISPID -4). The runtime hands
    /// back the collection's IEnumVARIANT wrapped in a managed enumerator.
    let newEnum (collection: obj) : IEnumerator =
        match invoke BindingFlags.GetProperty collection "[DISPID=-4]" [||] with
        | :? IEnumerator as direct -> direct
        | _ -> failwith "the COM collection cannot be enumerated"

    /// The enumerator of a collection: the one the runtime gives for a collection it sees as
    /// enumerable, which is the usual case; otherwise the one _NewEnum gives.
    let enumerator (collection: obj) : IEnumerator =
        match collection with
        | :? IEnumerable as items -> items.GetEnumerator()
        | _ -> newEnum collection

    /// Calls visit for every item the enumerator gives, then releases the enumerator. The items
    /// belong to the caller, who must release those that are COM objects.
    let drain (items: IEnumerator) (visit: obj -> unit) : unit =
        try
            while items.MoveNext() do
                visit items.Current
        finally
            match items with
            | :? ICustomAdapter as adapter ->
                (try
                    release (adapter.GetUnderlyingObject())
                 with _ ->
                     ())
            | _ -> ()

    /// Calls visit for every item of a COM collection. The items belong to the caller, who must
    /// release those that are COM objects; the enumerator is released here.
    let iterate (collection: obj) (visit: obj -> unit) : unit = drain (enumerator collection) visit
