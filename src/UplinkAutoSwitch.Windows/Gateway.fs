namespace UplinkAutoSwitch.Windows

open System
open System.Net
open System.Net.NetworkInformation
open System.Net.Sockets

/// "The uplink has a gateway": the test the controller used (Test-IPv4Gateway).
module Gateway =
    /// True when one of the addresses is an IPv4 gateway other than 0.0.0.0.
    let hasUsableIPv4 (gateways: IPAddress seq) : bool =
        gateways
        |> Seq.exists (fun address ->
            not (isNull address)
            && address.AddressFamily = AddressFamily.InterNetwork
            && not (address.Equals IPAddress.Any))

    /// True when the connection with this name is up and has an IPv4 default gateway.
    /// The name must match exactly: the list also holds filter interfaces such as
    /// "Ethernet_Uplink-QoS Packet Scheduler-0000". May throw NetworkInformationException.
    let hasIPv4Gateway (name: string) : bool =
        not (String.IsNullOrEmpty name)
        && NetworkInterface.GetAllNetworkInterfaces()
           |> Array.exists (fun candidate ->
               String.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase)
               && candidate.OperationalStatus = OperationalStatus.Up
               && hasUsableIPv4 (candidate.GetIPProperties().GatewayAddresses |> Seq.map (fun gateway -> gateway.Address)))
