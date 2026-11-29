namespace UplinkAutoSwitch.App

open System.Reflection

/// Names that the service, its installation and the command line share.
module ServiceIdentity =
    /// Name of the Windows service, and default name of the control pipe.
    [<Literal>]
    let Name = "UplinkAutoSwitch"

    [<Literal>]
    let DisplayName = "Uplink AutoSwitch (Wi-Fi reserve and ICS)"

    [<Literal>]
    let Description =
        "Keeps the Wi-Fi as a reserve for the cable uplink and is the only component that changes Internet Connection Sharing. Control: UplinkAutoSwitch.exe status, ics on, ics off, ics auto."

    [<Literal>]
    let ExecutableName = "UplinkAutoSwitch.exe"

/// Version of the executable, from Directory.Build.props.
module AppVersion =
    /// "1.0.0": the informational version without the source revision the SDK appends to it.
    let text: string =
        let assembly = Assembly.GetExecutingAssembly()
        let attribute = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()

        let raw =
            if isNull (box attribute) || isNull attribute.InformationalVersion then
                string (assembly.GetName().Version)
            else
                attribute.InformationalVersion

        match raw.IndexOf '+' with
        | -1 -> raw
        | index -> raw.Substring(0, index)
