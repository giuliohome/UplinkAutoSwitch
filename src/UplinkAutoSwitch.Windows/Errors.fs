namespace UplinkAutoSwitch.Windows

open System
open System.Reflection

/// How failures are worded in the Error texts of this library. The texts carry no time, counter
/// or identifier that changes from one call to the next: the engine writes a state line again
/// only when its text changes.
module Errors =
    /// Text on one line: a message that spans lines would break the one-entry-per-line log.
    let singleLine (text: string) : string =
        if isNull text then
            ""
        else
            String.Join(
                " ",
                text.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
            )

    /// The exception that carries the real failure, without the wrappers added by reflection
    /// (late-bound COM calls) and by tasks.
    let rec unwrap (error: exn) : exn =
        match error with
        | :? TargetInvocationException as wrapper when not (isNull wrapper.InnerException) ->
            unwrap wrapper.InnerException
        | :? AggregateException as wrapper when wrapper.InnerExceptions.Count = 1 -> unwrap wrapper.InnerExceptions.[0]
        | _ -> error

    /// HRESULT of the failure: for a COM call it is the code the call returned.
    let hresult (error: exn) : int = (unwrap error).HResult

    /// Exception type, HRESULT and message. The type alone is never enough: the runtime maps
    /// E_ACCESSDENIED to UnauthorizedAccessException, not to COMException.
    /// Never throws: this runs inside exception handlers, also on threads where an exception that
    /// escapes ends the process. An exception whose own message cannot be read is described by
    /// its type.
    let describe (error: exn) : string =
        try
            let inner = unwrap error
            sprintf "%s 0x%08X: %s" (inner.GetType().Name) inner.HResult (singleLine inner.Message)
        with _ ->
            try
                sprintf "%s (its message cannot be read)" ((unwrap error).GetType().Name)
            with _ ->
                "unknown failure"

/// A failure together with the step it happened in: its text is the Error of the operation.
type internal StepFailure(text: string) =
    inherit Exception(text)

/// Operations made of steps that can each fail: the Error says which step failed and why.
module internal Steps =
    let fail (text: string) : 'T = raise (StepFailure text)

    /// Runs one step. Whatever it throws becomes a failure whose text begins with the step.
    let step (what: string) (action: unit -> 'T) : 'T =
        try
            action ()
        with
        | :? StepFailure -> reraise ()
        | error -> fail (sprintf "%s: %s" what (Errors.describe error))

    /// Runs the steps of an operation: Error carries the text of the step that failed.
    let run (work: unit -> 'T) : Result<'T, string> =
        try
            Ok(work ())
        with
        | :? StepFailure as failure -> Error failure.Message
        | error -> Error(Errors.describe error)
