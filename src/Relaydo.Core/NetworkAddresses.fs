namespace Relaydo.Core

open System.Net
open System.Net.NetworkInformation
open System.Net.Sockets

/// This device's own addresses, advertised to peers so they can reach it later (LAN, Hamachi, Radmin, ZeroTier…).
module NetworkAddresses =

    let private usable (address: IPAddress) =
        not (IPAddress.IsLoopback address)
        && match address.AddressFamily with
           | AddressFamily.InterNetwork ->
               let b = address.GetAddressBytes()
               not (b[0] = 169uy && b[1] = 254uy) // link-local (no DHCP)
           | AddressFamily.InterNetworkV6 ->
               not address.IsIPv6LinkLocal && not address.IsIPv6Multicast && not address.IsIPv4MappedToIPv6
           | _ -> false

    /// Unicast addresses of interfaces that are up, IPv4 first. Empty when the OS hides the list.
    let local () : IPAddress list =
        try
            NetworkInterface.GetAllNetworkInterfaces()
            |> Seq.filter (fun nic ->
                nic.OperationalStatus = OperationalStatus.Up
                && nic.NetworkInterfaceType <> NetworkInterfaceType.Loopback)
            |> Seq.collect (fun nic -> nic.GetIPProperties().UnicastAddresses |> Seq.map (fun u -> u.Address))
            |> Seq.filter usable
            |> Seq.distinct
            |> Seq.sortBy (fun a -> if a.AddressFamily = AddressFamily.InterNetwork then 0 else 1)
            |> Seq.truncate 12
            |> List.ofSeq
        with
        | :? NetworkInformationException
        | :? System.PlatformNotSupportedException -> []
