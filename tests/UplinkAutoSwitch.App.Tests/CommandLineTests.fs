/// The command line: every command, every option, every way to get it wrong, and the command
/// line the service is registered with.
module UplinkAutoSwitch.App.Tests.CommandLineTests

open System
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.App
open UplinkAutoSwitch.App.Tests.Support

let private parsed (arguments: string list) : Command =
    match CommandLine.parse arguments with
    | Ok command -> command
    | Error problem -> failwithf "%A was refused: %s" arguments problem

let private refused (arguments: string list) : string =
    match CommandLine.parse arguments with
    | Ok command -> failwithf "%A was accepted as %A" arguments command
    | Error problem -> problem

let private client (request: Request) : Command =
    Command.Client(request, ClientOptions.defaults)

// ---- commands ------------------------------------------------------------------------------

[<Fact>]
let ``no arguments is the command without a name`` () =
    Assert.Equal(Command.NoCommand, parsed [])

[<Fact>]
let ``help is asked with --help, -h, -? or /? and wins over everything else on the line`` () =
    for spelling in [ "--help"; "-h"; "-?"; "/?" ] do
        Assert.Equal(Command.Help, parsed [ spelling ])

    Assert.Equal(Command.Help, parsed [ "status"; "--help" ])
    Assert.Equal(Command.Help, parsed [ "--help"; "install"; "--allow-user"; userOne ])
    Assert.Equal(Command.Help, parsed [ "nonsense"; "--help" ])

[<Fact>]
let ``--version stands alone`` () =
    Assert.Equal(Command.Version, parsed [ "--version" ])
    Assert.Contains("--version does not apply to 'status'", refused [ "status"; "--version" ])
    Assert.Contains("--json does not apply to --version", refused [ "--version"; "--json" ])

[<Fact>]
let ``service takes the users to admit and the console flag`` () =
    Assert.Equal(Command.Service([], false), parsed [ "service" ])
    Assert.Equal(Command.Service([ userOne ], false), parsed [ "service"; "--allow-user"; userOne ])

    Assert.Equal(
        Command.Service([ userOne; userTwo ], false),
        parsed [ "service"; "--allow-user"; userOne; "--allow-user"; userTwo ]
    )

    Assert.Equal(Command.Service([], true), parsed [ "service"; "--console" ])
    Assert.Equal(Command.Service([ userTwo ], true), parsed [ "--console"; "--allow-user"; userTwo; "service" ])

[<Fact>]
let ``a SID given twice is admitted once and every SID is written in its canonical form`` () =
    Assert.Equal(
        Command.Service([ userOne ], false),
        parsed [ "service"; "--allow-user"; userOne; "--allow-user"; userOne ]
    )

    Assert.Equal(Command.Service([ "S-1-5-18" ], false), parsed [ "service"; "--allow-user"; "s-1-5-18" ])

[<Fact>]
let ``install takes the users to admit and nothing else`` () =
    Assert.Equal(Command.Install [], parsed [ "install" ])
    Assert.Equal(Command.Install [ userOne ], parsed [ "install"; "--allow-user"; userOne ])

    Assert.Equal(
        Command.Install [ userOne; userTwo ],
        parsed [ "install"; "--allow-user"; userOne; "--allow-user"; userTwo ]
    )

    Assert.Contains("--console does not apply to 'install'", refused [ "install"; "--console" ])
    Assert.Contains("--json does not apply to 'install'", refused [ "install"; "--json" ])
    Assert.Contains("--pipe does not apply to 'install'", refused [ "install"; "--pipe"; "x" ])

[<Fact>]
let ``uninstall and check take no option`` () =
    Assert.Equal(Command.Uninstall, parsed [ "uninstall" ])
    Assert.Equal(Command.Check, parsed [ "check" ])
    Assert.Contains("--json does not apply to 'uninstall'", refused [ "uninstall"; "--json" ])
    Assert.Contains("--allow-user does not apply to 'check'", refused [ "check"; "--allow-user"; userOne ])
    Assert.Contains("--timeout does not apply to 'check'", refused [ "check"; "--timeout"; "5" ])

[<Fact>]
let ``every command for the service becomes its request`` () =
    Assert.Equal(client Status, parsed [ "status" ])
    Assert.Equal(client IcsOn, parsed [ "ics"; "on" ])
    Assert.Equal(client IcsOff, parsed [ "ics"; "off" ])
    Assert.Equal(client IcsAuto, parsed [ "ics"; "auto" ])
    Assert.Equal(client Pause, parsed [ "pause" ])
    Assert.Equal(client Resume, parsed [ "resume" ])

[<Fact>]
let ``shutdown cancel also withdraws a confirmed shutdown`` () =
    Assert.Equal(client (ShutdownCancel true), parsed [ "shutdown"; "cancel" ])

// ---- options of the client commands --------------------------------------------------------

[<Fact>]
let ``the default options are no JSON, the configured pipe and sixty seconds`` () =
    Assert.Equal(
        { Json = false
          Pipe = None
          TimeoutSeconds = 60.0 },
        ClientOptions.defaults
    )

[<Fact>]
let ``--json, --pipe and --timeout are taken by every client command, in any position`` () =
    let options =
        { Json = true
          Pipe = Some "UplinkAppTest-x"
          TimeoutSeconds = 5.0 }

    for words, request in
        [ [ "status" ], Status
          [ "ics"; "on" ], IcsOn
          [ "ics"; "off" ], IcsOff
          [ "ics"; "auto" ], IcsAuto
          [ "pause" ], Pause
          [ "resume" ], Resume
          [ "shutdown"; "cancel" ], ShutdownCancel true ] do
        let expected = Command.Client(request, options)
        Assert.Equal(expected, parsed (words @ [ "--json"; "--pipe"; "UplinkAppTest-x"; "--timeout"; "5" ]))
        Assert.Equal(expected, parsed ([ "--timeout"; "5"; "--pipe"; "UplinkAppTest-x"; "--json" ] @ words))

[<Fact>]
let ``what SetICS.ps1 and UnsetICS.ps1 send is understood`` () =
    Assert.Equal(
        Command.Client(
            IcsOn,
            { ClientOptions.defaults with
                Json = true }
        ),
        parsed [ "ics"; "on"; "--json" ]
    )

    Assert.Equal(
        Command.Client(
            IcsOff,
            { ClientOptions.defaults with
                Json = true
                Pipe = Some "UplinkScriptTest-wrapper" }
        ),
        parsed [ "ics"; "off"; "--json"; "--pipe"; "UplinkScriptTest-wrapper" ]
    )

[<Fact>]
let ``--timeout accepts a fraction of a second`` () =
    Assert.Equal(
        Command.Client(
            Status,
            { ClientOptions.defaults with
                TimeoutSeconds = 2.5 }
        ),
        parsed [ "status"; "--timeout"; "2.5" ]
    )

[<Fact>]
let ``--timeout must be a number of seconds greater than zero, given once`` () =
    for wrong in [ "0"; "-1"; "abc"; "1,5"; "NaN"; "Infinity"; "100000" ] do
        Assert.Contains("--timeout needs a number of seconds between 0 and 86400", refused [ "status"; "--timeout"; wrong ])

    Assert.Contains("--timeout needs a number of seconds", refused [ "status"; "--timeout" ])
    Assert.Contains("--timeout needs a number of seconds", refused [ "status"; "--timeout"; "--json" ])
    Assert.Contains("--timeout is given twice", refused [ "status"; "--timeout"; "1"; "--timeout"; "2" ])

[<Fact>]
let ``--pipe needs one plain name`` () =
    Assert.Contains("--pipe needs a pipe name", refused [ "status"; "--pipe" ])
    Assert.Contains("--pipe needs a pipe name", refused [ "status"; "--pipe"; "--json" ])
    Assert.Contains("--pipe needs a pipe name", refused [ "status"; "--pipe"; " " ])
    Assert.Contains("without a path", refused [ "status"; "--pipe"; @"\\.\pipe\x" ])
    Assert.Contains("without a path", refused [ "status"; "--pipe"; "a/b" ])
    Assert.Contains("--pipe is given twice", refused [ "status"; "--pipe"; "a"; "--pipe"; "b" ])

[<Fact>]
let ``the options of the service do not apply to the client commands, nor the other way`` () =
    Assert.Contains("--allow-user does not apply to 'status'", refused [ "status"; "--allow-user"; userOne ])
    Assert.Contains("--console does not apply to 'ics on'", refused [ "ics"; "on"; "--console" ])
    Assert.Contains("--json does not apply to 'service'", refused [ "service"; "--json" ])
    Assert.Contains("--pipe does not apply to 'service'", refused [ "service"; "--pipe"; "x" ])
    Assert.Contains("--timeout does not apply to 'service'", refused [ "service"; "--timeout"; "5" ])

// ---- what is refused -----------------------------------------------------------------------

[<Fact>]
let ``--allow-user needs a SID in the numeric form`` () =
    Assert.Contains("--allow-user needs a SID", refused [ "install"; "--allow-user" ])
    Assert.Contains("--allow-user needs a SID", refused [ "service"; "--allow-user"; "--console" ])
    Assert.Contains("'alice' is not a SID (S-1-...)", refused [ "install"; "--allow-user"; "alice" ])
    // An SDDL alias (Everyone) must not slip in.
    Assert.Contains("'WD' is not a SID", refused [ "install"; "--allow-user"; "WD" ])
    Assert.Contains("is not a valid SID", refused [ "install"; "--allow-user"; "S-1-x" ])

[<Fact>]
let ``an unknown option is refused by name`` () =
    Assert.Equal("unknown option '--bogus'", refused [ "status"; "--bogus" ])
    Assert.Equal("unknown option '-x'", refused [ "-x" ])
    Assert.Equal("unknown option '--JSON'", refused [ "status"; "--JSON" ])

[<Fact>]
let ``an unknown command is refused, also when only its case differs`` () =
    Assert.Equal("unknown command 'frobnicate'", refused [ "frobnicate" ])
    Assert.Equal("unknown command 'STATUS'", refused [ "STATUS" ])
    Assert.Equal("unknown command 'status now'", refused [ "status"; "now" ])
    Assert.Equal("unknown command 'install uninstall'", refused [ "install"; "uninstall" ])

[<Fact>]
let ``ics and shutdown need their second word`` () =
    Assert.Contains("'ics' needs on, off or auto", refused [ "ics" ])
    Assert.Contains("'ics' needs on, off or auto", refused [ "ics"; "maybe" ])
    Assert.Contains("'ics' needs on, off or auto", refused [ "ics"; "on"; "off" ])
    Assert.Contains("'shutdown' needs cancel", refused [ "shutdown" ])
    Assert.Contains("'shutdown' needs cancel", refused [ "shutdown"; "now" ])

[<Fact>]
let ``an option without a command is refused`` () =
    Assert.Equal("--json needs a command", refused [ "--json" ])
    Assert.Equal("--pipe needs a command", refused [ "--pipe"; "x" ])
    Assert.Equal("--allow-user needs a command", refused [ "--allow-user"; userOne ])
    Assert.Equal("--console needs a command", refused [ "--console" ])

// ---- the registered command line -----------------------------------------------------------

let private exe = @"C:\Program Files\UplinkAutoSwitch\UplinkAutoSwitch.exe"

[<Fact>]
let ``the registered command line is the quoted executable, service, and one --allow-user for each user`` () =
    Assert.Equal(
        "\"C:\\Program Files\\UplinkAutoSwitch\\UplinkAutoSwitch.exe\" service",
        CommandLine.serviceCommandLine exe []
    )

    Assert.Equal(
        sprintf "\"C:\\Program Files\\UplinkAutoSwitch\\UplinkAutoSwitch.exe\" service --allow-user %s" userOne,
        CommandLine.serviceCommandLine exe [ userOne ]
    )

    Assert.Equal(
        sprintf
            "\"C:\\Program Files\\UplinkAutoSwitch\\UplinkAutoSwitch.exe\" service --allow-user %s --allow-user %s"
            userOne
            userTwo,
        CommandLine.serviceCommandLine exe [ userOne; userTwo ]
    )

[<Fact>]
let ``a registered command line is read back into its executable and its users`` () =
    for users in [ []; [ userOne ]; [ userOne; userTwo ] ] do
        match CommandLine.parseRegistered (CommandLine.serviceCommandLine exe users) with
        | Ok registered ->
            Assert.Equal(exe, registered.Executable)
            Assert.Equal<string list>(users, registered.AllowUsers)
        | Error problem -> failwith problem

[<Fact>]
let ``what the Service Control Manager starts is what the parser understands`` () =
    // The manager splits the registered command line; the arguments reach the program like this.
    for users in [ []; [ userOne ]; [ userOne; userTwo ] ] do
        match CommandLine.split (CommandLine.serviceCommandLine exe users) with
        | executable :: arguments ->
            Assert.Equal(exe, executable)
            Assert.Equal(Command.Service(users, false), parsed arguments)
        | [] -> failwith "no words"

[<Fact>]
let ``a registration without arguments runs the service too and admits nobody`` () =
    Assert.Equal(
        Ok
            { Executable = exe
              AllowUsers = [] },
        CommandLine.parseRegistered (sprintf "\"%s\"" exe)
    )

    Assert.Equal(
        Ok
            { Executable = @"C:\Uplink\UplinkAutoSwitch.exe"
              AllowUsers = [] },
        CommandLine.parseRegistered @"C:\Uplink\UplinkAutoSwitch.exe"
    )

[<Fact>]
let ``a registration with other arguments is not the service`` () =
    let problem (commandLine: string) : string =
        match CommandLine.parseRegistered commandLine with
        | Ok registered -> failwithf "accepted: %A" registered
        | Error text -> text

    Assert.Contains("the arguments are not 'service", problem (sprintf "\"%s\" status" exe))
    Assert.Contains("the arguments are not 'service", problem (sprintf "\"%s\" service --console" exe))
    Assert.Contains("is not a SID", problem (sprintf "\"%s\" service --allow-user alice" exe))
    Assert.Contains("unknown option", problem (sprintf "\"%s\" service --verbose" exe))
    Assert.Equal("the command line is empty", problem "   ")

[<Fact>]
let ``a command line is split at blanks, and quotes keep blanks inside a word`` () =
    Assert.Equal<string list>([ "a"; "b c"; "d" ], CommandLine.split "a \"b c\"   d")
    Assert.Equal<string list>([ @"C:\Program Files\x.exe"; "service" ], CommandLine.split "\"C:\\Program Files\\x.exe\" service")
    Assert.Equal<string list>([ "" ], CommandLine.split "\"\"")
    Assert.Equal<string list>([], CommandLine.split "")
    Assert.Equal<string list>([], CommandLine.split null)

// ---- the usage text ------------------------------------------------------------------------

[<Fact>]
let ``the usage text names every command, every option, the exit codes and the paths in use`` () =
    let text =
        String.Join("\n", CommandLine.usage @"C:\X\appsettings.json" @"C:\Y\UplinkAutoSwitch.log")

    for word in
        [ "service [--allow-user <SID>]... [--console]"
          "install [--allow-user <SID>]..."
          "uninstall"
          "check"
          "status"
          "ics on"
          "ics off"
          "ics auto"
          "pause | resume"
          "shutdown cancel"
          "--json"
          "--pipe <name>"
          "--timeout <seconds>"
          "(default 60)"
          "--help"
          "--version"
          "not-running, timeout, disconnected or access-denied"
          "0  the service answered ok"
          "1  the service answered with an error"
          "2  wrong usage"
          "3  the service cannot be reached"
          "5  access to the pipe was denied"
          @"C:\X\appsettings.json"
          @"C:\Y\UplinkAutoSwitch.log" ] do
        Assert.Contains(word, text)

    // Nothing in it is wider than a console.
    for line in CommandLine.usage "c" "l" do
        Assert.True(line.Length <= 110, line)
