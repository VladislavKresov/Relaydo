namespace Relaydo.Protocol

open System
open System.Net
open System.Text

/// Contents of the pairing QR code, as a URI the phone camera can open:
/// relaydo://pair?v=1&amp;k=&lt;key&gt;&amp;s=&lt;secret&gt;&amp;n=&lt;name&gt;&amp;a=&lt;ip:port&gt;,&lt;ip:port&gt;
/// The key lets the scanning device pin the server identity, so pairing by QR resists a man in the middle.
type PairingLink =
    { PublicKey: byte[]
      Secret: byte[]
      DeviceName: string
      EndPoints: IPEndPoint list }

module PairingLink =
    [<Literal>]
    let Scheme = "relaydo"

    let private b64url (bytes: byte[]) =
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

    let private fromB64url (s: string) =
        let s = s.Replace('-', '+').Replace('_', '/')
        let padded = s + String('=', (4 - s.Length % 4) % 4)
        Convert.FromBase64String padded

    let toUri (link: PairingLink) : string =
        let sb = StringBuilder()
        sb.Append(Scheme).Append("://pair?v=1")
          .Append("&k=").Append(b64url link.PublicKey)
          .Append("&s=").Append(b64url link.Secret)
          .Append("&n=").Append(Uri.EscapeDataString link.DeviceName)
          .Append("&a=").Append(link.EndPoints |> List.map string |> String.concat ",") |> ignore
        sb.ToString()

    let tryParse (text: string) : Result<PairingLink, string> =
        try
            let uri = Uri(text.Trim())
            if not (uri.Scheme.Equals(Scheme, StringComparison.OrdinalIgnoreCase)) || uri.Host <> "pair" then
                Error "Не ссылка спаривания Relaydo"
            else
                let query =
                    uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.choose (fun part ->
                        match part.Split('=', 2) with
                        | [| k; v |] -> Some(k, Uri.UnescapeDataString v)
                        | _ -> None)
                    |> Map.ofArray
                let get k = Map.tryFind k query
                match get "v", get "k", get "s", get "a" with
                | Some "1", Some k, Some s, Some a ->
                    let key = fromB64url k
                    let secret = fromB64url s
                    if key.Length <> Wire.PublicKeySize || secret.Length <> Wire.SecretSize then
                        Error "Повреждённая ссылка спаривания"
                    else
                        let endpoints =
                            a.Split(',', StringSplitOptions.RemoveEmptyEntries)
                            |> Array.choose (fun e ->
                                match IPEndPoint.TryParse e with
                                | true, NonNull ep when ep.Port > 0 -> Some ep
                                | _ -> None)
                            |> Array.truncate Wire.MaxAddresses
                            |> List.ofArray
                        if endpoints.IsEmpty then
                            Error "В ссылке нет адресов устройства"
                        else
                            Ok
                                { PublicKey = key
                                  Secret = secret
                                  DeviceName = get "n" |> Option.defaultValue ""
                                  EndPoints = endpoints }
                | Some v, _, _, _ when v <> "1" -> Error "Ссылка от более новой версии Relaydo"
                | _ -> Error "Неполная ссылка спаривания"
        with
        | :? UriFormatException
        | :? FormatException -> Error "Не ссылка спаривания Relaydo"
