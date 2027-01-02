/*
 * Copyright (c) 2026-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of DownloadServer <https://github.com/OpenChargingCloud/DownloadServer>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using System.Diagnostics.CodeAnalysis;

using Newtonsoft.Json.Linq;

using cloud.charging.open.protocols.WWCP.Node.Configuration;

#endregion

namespace cloud.charging.open.DownloadServer
{

    /// <summary>
    /// Whether the download port asks connecting clients for a TLS client
    /// certificate (mutual TLS), and what happens when none is presented.
    /// </summary>
    public enum DownloadClientCertificates
    {

        /// <summary>
        /// No client certificate is asked for; charging stations sign in by
        /// HTTP Basic Auth (or without credentials where anonymousHTTP is true).
        /// </summary>
        None,

        /// <summary>
        /// The TLS handshake asks for a client certificate: a valid one signs
        /// the client in without HTTP Basic Auth, an invalid one ends the
        /// connection, and a client that presents none falls back to HTTP Basic
        /// Auth (or anonymousHTTP).
        /// </summary>
        Optional,

        /// <summary>
        /// Every connection to the download port must present a valid TLS
        /// client certificate.
        /// </summary>
        Required

    }


    /// <summary>
    /// Extensions for <see cref="DownloadClientCertificates"/>.
    /// </summary>
    public static class DownloadClientCertificatesExtensions
    {

        public static String AsText(this DownloadClientCertificates Mode)

            => Mode switch {
                   DownloadClientCertificates.Optional => "optional",
                   DownloadClientCertificates.Required => "required",
                   _                                   => "none"
               };

        public static Boolean TryParse(JToken                             Token,
                                       String                             Path,
                                       out DownloadClientCertificates     Mode,
                                       [NotNullWhen(false)] out String?   Error)
        {

            Mode   = DownloadClientCertificates.None;
            Error  = null;

            switch (Token)
            {

                case JValue { Type: JTokenType.Boolean } flag:
                    Mode = flag.Value<Boolean>()
                               ? DownloadClientCertificates.Required
                               : DownloadClientCertificates.None;
                    return true;

                case JValue { Type: JTokenType.String } text:
                    switch (text.Value<String>()?.Trim().ToLowerInvariant())
                    {

                        case "none":
                            Mode = DownloadClientCertificates.None;
                            return true;

                        case "optional":
                            Mode = DownloadClientCertificates.Optional;
                            return true;

                        case "required":
                            Mode = DownloadClientCertificates.Required;
                            return true;

                        default:
                            Error = $"'{Path}' is '{text.Value<String>()}', and may be \"none\", \"optional\" or \"required\".";
                            return false;

                    }

                default:
                    Error = $"'{Path}' may be \"none\", \"optional\" or \"required\" (or true/false).";
                    return false;

            }

        }

    }


    /// <summary>
    /// Where the CA certificates that vouch for TLS client certificates on the
    /// download port come from: the node's certificate store ("clientRoot", with
    /// "tlsIntermediate" to build chains), or a PEM bundle file kept on disk.
    /// </summary>
    /// <param name="PEMFile">The PEM file holding one or more CA certificates; null for the certificate store.</param>
    public sealed record DownloadClientCASource(String? PEMFile = null)
    {

        #region Properties

        /// <summary>
        /// The node's certificate store.
        /// </summary>
        public static DownloadClientCASource Store { get; } = new ();

        /// <summary>
        /// Whether the client CAs come from the node's certificate store.
        /// </summary>
        public Boolean IsStore
            => PEMFile is null;

        #endregion


        #region Beside(ConfigurationFile)

        /// <summary>
        /// A relative path resolved beside the configuration file that names it.
        /// </summary>
        public DownloadClientCASource Beside(String ConfigurationFile)
        {

            if (IsStore)
                return this;

            var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(ConfigurationFile)) ?? "";

            return new (System.IO.Path.GetFullPath(PEMFile!, directory));

        }

        #endregion

        #region ToJSON() / ToString()

        public JToken ToJSON()

            => IsStore
                   ? WebTLSConfiguration.StoreText
                   : PEMFile!;

        public override String ToString()

            => IsStore
                   ? "the certificate store"
                   : PEMFile!;

        #endregion

    }


    /// <summary>
    /// The "tls" of the "downloadServer" section: the download port served over
    /// TLS with a certificate of its own - out of the certificate store for the
    /// listener "download", or a pair of PEM files - and, where asked for,
    /// mutual TLS client certificate authentication.
    /// </summary>
    /// <param name="Certificate">Where the download port's server certificate comes from; the certificate store where absent.</param>
    /// <param name="ClientCertificates">Whether connecting clients are asked for a TLS client certificate ("none", "optional" or "required").</param>
    /// <param name="ClientCA">Where the CA certificates client certificates must chain to come from; the certificate store ("clientRoot") where absent.</param>
    /// <param name="KnownDownloadersOnly">Whether a client certificate's common name must match an active downloader account on this node.</param>
    public sealed record DownloadTLSConfiguration(WebCertificateSource?        Certificate           = null,
                                                  DownloadClientCertificates?  ClientCertificates    = null,
                                                  DownloadClientCASource?      ClientCA              = null,
                                                  Boolean?                     KnownDownloadersOnly  = null)
    {

        #region Data

        private static readonly String[] allowedKeys = [
            "certificate",
            "clientCertificates",
            "clientCA",
            "knownDownloadersOnly"
        ];

        private static readonly String[] allowedCertificateKeys = [
            "fullchain",
            "privateKey"
        ];

        #endregion

        #region Properties

        /// <summary>
        /// Whether and how client certificates are asked for; <see cref="DownloadClientCertificates.None"/> where absent.
        /// </summary>
        public DownloadClientCertificates EffectiveClientCertificates
            => ClientCertificates ?? DownloadClientCertificates.None;

        /// <summary>
        /// Where client CA trust anchors come from; <see cref="DownloadClientCASource.Store"/> where absent.
        /// </summary>
        public DownloadClientCASource EffectiveClientCA
            => ClientCA ?? DownloadClientCASource.Store;

        /// <summary>
        /// Whether a valid client certificate's common name must also be an
        /// active account able to download on this node.
        /// </summary>
        public Boolean RequiresDownloaderAccount
            => KnownDownloadersOnly == true;

        #endregion


        #region (static) TryParse(JSON, Path, out Configuration, out Error)

        /// <summary>
        /// Parse "downloadServer.tls", or return one clear sentence saying what
        /// is wrong with it.
        /// </summary>
        public static Boolean TryParse(JObject                                            JSON,
                                       String                                             Path,
                                       [NotNullWhen(true)]  out DownloadTLSConfiguration? Configuration,
                                       [NotNullWhen(false)] out String?                   Error)
        {

            Configuration  = null;
            Error          = null;

            if (JSON.ContainsKey("redirectPort"))
            {
                Error = $"'{Path}' says 'redirectPort': the download port redirects nowhere - a charging station is told its URL, and HTTPS in it where the port speaks TLS.";
                return false;
            }

            foreach (var property in JSON.Properties())
                if (!allowedKeys.Contains(property.Name, StringComparer.Ordinal))
                {
                    Error = $"'{Path}' says '{property.Name}', and may say nothing but '{String.Join("', '", allowedKeys)}'.";
                    return false;
                }

            #region certificate

            WebCertificateSource? certificate = null;

            switch (JSON["certificate"])
            {

                case null:
                case { Type: JTokenType.Null }:
                    break;

                case JValue { Type: JTokenType.String } text:

                    if (!String.Equals(text.Value<String>()?.Trim(), WebTLSConfiguration.StoreText, StringComparison.OrdinalIgnoreCase))
                    {
                        Error = $"'{Path}.certificate' is '{text.Value<String>()}', and may be \"{WebTLSConfiguration.StoreText}\" or {{ \"fullchain\": \"<file>\", \"privateKey\": \"<file>\" }}.";
                        return false;
                    }

                    certificate = WebCertificateSource.Store;
                    break;

                case JObject files:

                    foreach (var property in files.Properties())
                        if (!allowedCertificateKeys.Contains(property.Name, StringComparer.Ordinal))
                        {
                            Error = $"'{Path}.certificate' says '{property.Name}', and may say nothing but '{String.Join("', '", allowedCertificateKeys)}'.";
                            return false;
                        }

                    if (!TryReadOptionalPath(files, "fullchain",  $"{Path}.certificate", out var fullChain,  out Error) ||
                        !TryReadOptionalPath(files, "privateKey", $"{Path}.certificate", out var privateKey, out Error))
                        return false;

                    if (fullChain is null)
                    {
                        Error = $"'{Path}.certificate.fullchain' is missing: the PEM file with the certificate and its intermediates - certbot's fullchain.pem.";
                        return false;
                    }

                    certificate = new WebCertificateSource(fullChain, privateKey);
                    break;

                default:
                    Error = $"'{Path}.certificate' may be \"{WebTLSConfiguration.StoreText}\" or {{ \"fullchain\": \"<file>\", \"privateKey\": \"<file>\" }}.";
                    return false;

            }

            #endregion

            #region clientCertificates

            DownloadClientCertificates? clientCertificates = null;

            if (JSON["clientCertificates"] is JToken clientToken && clientToken.Type != JTokenType.Null)
            {

                if (!DownloadClientCertificatesExtensions.TryParse(clientToken, $"{Path}.clientCertificates", out var parsedMode, out Error))
                    return false;

                clientCertificates = parsedMode;

            }

            #endregion

            #region clientCA

            DownloadClientCASource? clientCA = null;

            if (JSON["clientCA"] is JToken caToken && caToken.Type != JTokenType.Null)
            {

                if (caToken.Type != JTokenType.String || String.IsNullOrWhiteSpace(caToken.Value<String>()))
                {
                    Error = $"'{Path}.clientCA' must be \"{WebTLSConfiguration.StoreText}\" or the path to a PEM file of CA certificates.";
                    return false;
                }

                var caValue = caToken.Value<String>()!.Trim();

                if (caValue.Length > WebTLSConfiguration.MaxPathLength)
                {
                    Error = $"'{Path}.clientCA' is longer than {WebTLSConfiguration.MaxPathLength} characters.";
                    return false;
                }

                clientCA = String.Equals(caValue, WebTLSConfiguration.StoreText, StringComparison.OrdinalIgnoreCase)
                               ? DownloadClientCASource.Store
                               : new DownloadClientCASource(caValue);

            }

            #endregion

            #region knownDownloadersOnly

            Boolean? knownDownloadersOnly = null;

            if (JSON["knownDownloadersOnly"] is JToken knownToken && knownToken.Type != JTokenType.Null)
            {

                if (knownToken.Type != JTokenType.Boolean)
                {
                    Error = $"'{Path}.knownDownloadersOnly' is neither true nor false: '{knownToken}'.";
                    return false;
                }

                knownDownloadersOnly = knownToken.Value<Boolean>();

            }

            #endregion

            Configuration = new DownloadTLSConfiguration(certificate,
                                                         clientCertificates,
                                                         clientCA,
                                                         knownDownloadersOnly);

            return true;

        }

        private static Boolean TryReadOptionalPath(JObject                           JSON,
                                                   String                            Key,
                                                   String                            Path,
                                                   out String?                       Value,
                                                   [NotNullWhen(false)] out String?  Error)
        {

            Value  = null;
            Error  = null;

            if (JSON[Key] is not JToken token || token.Type == JTokenType.Null)
                return true;

            if (token.Type != JTokenType.String || String.IsNullOrWhiteSpace(token.Value<String>()))
            {
                Error = $"'{Path}.{Key}' is no file path: '{token}'.";
                return false;
            }

            var text = token.Value<String>()!.Trim();

            if (text.Length > WebTLSConfiguration.MaxPathLength)
            {
                Error = $"'{Path}.{Key}' is longer than {WebTLSConfiguration.MaxPathLength} characters.";
                return false;
            }

            Value = text;
            return true;

        }

        #endregion

        #region Over(Below)

        /// <summary>
        /// This, where it says something, and what the given one says where it
        /// does not: command-line switches over the configuration file.
        /// </summary>
        public DownloadTLSConfiguration Over(DownloadTLSConfiguration? Below)

            => new (Certificate           ?? Below?.Certificate,
                    ClientCertificates    ?? Below?.ClientCertificates,
                    ClientCA              ?? Below?.ClientCA,
                    KnownDownloadersOnly  ?? Below?.KnownDownloadersOnly);

        #endregion

        #region ToJSON() / ToString()

        public JObject ToJSON()
        {

            var json = new JObject();

            if (Certificate          is not null)  json.Add("certificate",           Certificate.ToJSON());
            if (ClientCertificates   is not null)  json.Add("clientCertificates",    ClientCertificates.Value.AsText());
            if (ClientCA             is not null)  json.Add("clientCA",              ClientCA.ToJSON());
            if (KnownDownloadersOnly is not null)  json.Add("knownDownloadersOnly",  KnownDownloadersOnly.Value);

            return json;

        }

        public override String ToString()

            => $"HTTPS with a certificate from {(Certificate ?? WebCertificateSource.Store)}" +
               (EffectiveClientCertificates != DownloadClientCertificates.None
                    ? $", client certificates {EffectiveClientCertificates.AsText()} (CA from {EffectiveClientCA})"
                    : "");

        #endregion

    }

}
