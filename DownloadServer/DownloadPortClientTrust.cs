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

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.Logging;

#endregion

namespace cloud.charging.open.DownloadServer
{

    /// <summary>
    /// Validates TLS client certificates presented on the download port (mTLS)
    /// against the node's certificate store ("clientRoot", with
    /// "tlsIntermediate" to build chains) or a hot-reloaded PEM CA bundle file
    /// - never against the operating system's public browser trust store.
    /// </summary>
    public sealed class DownloadPortClientTrust : IDisposable
    {

        #region Data

        /// <summary>
        /// Extended Key Usage OID for TLS Web Client Authentication (id-kp-clientAuth).
        /// </summary>
        public const String ClientAuthenticationOID = "1.3.6.1.5.5.7.3.2";

        private const Int32 MaxCachedHandshakes = 4096;

        private readonly CertificateStore  store;
        private readonly TimeProvider      clock;
        private readonly EventLog          log;
        private readonly Action            onRefused;

        private readonly Lock              fileLock       = new ();
        private          DateTime          fileWriteUtc   = DateTime.MinValue;
        private          Int64             fileLength     = -1;
        private          X509Certificate2[] fileAnchors       = [];
        private          X509Certificate2[] fileIntermediates = [];
        private          String?           lastFileError;

        /// <summary>
        /// Remembers which trust anchor a client leaf certificate chained to at
        /// its TLS handshake so that subsequent HTTP keep-alive requests on the
        /// same connection verify in O(1) that the anchor is still switched on
        /// and valid.
        /// </summary>
        private readonly ConcurrentDictionary<String, (String AnchorThumbprint, DateTimeOffset NotAfter)> verifiedHandshakes
            = new (StringComparer.OrdinalIgnoreCase);

        #endregion

        #region Properties

        /// <summary>
        /// Whether a TLS client certificate is optional or required.
        /// </summary>
        public DownloadClientCertificates  Mode                  { get; }

        /// <summary>
        /// Where the client CA certificates come from.
        /// </summary>
        public DownloadClientCASource      Source                { get; }

        /// <summary>
        /// Whether a valid client certificate's common name must also match an
        /// active account able to download on this node.
        /// </summary>
        public Boolean                     KnownDownloadersOnly  { get; }

        /// <summary>
        /// Why the client CA PEM file as it stands on disk was not taken, or null.
        /// </summary>
        public String? LastError
        {
            get
            {
                if (!Source.IsStore)
                    EnsureFileLoaded();

                return lastFileError;
            }
        }

        /// <summary>
        /// How many active, currently valid client CA trust anchors are
        /// available right now.
        /// </summary>
        public Int32 ActiveAnchorCount
        {
            get
            {
                var (anchors, intermediates, dispose) = LoadMaterial();
                try
                {
                    return anchors.Count;
                }
                finally
                {
                    if (dispose)
                    {
                        DisposeAll(anchors);
                        DisposeAll(intermediates);
                    }
                }
            }
        }

        #endregion

        #region Constructor(s)

        public DownloadPortClientTrust(DownloadClientCertificates  Mode,
                                       DownloadClientCASource      Source,
                                       Boolean                     KnownDownloadersOnly,
                                       CertificateStore            Store,
                                       TimeProvider                Clock,
                                       EventLog                    Log,
                                       Action                      OnRefused)
        {

            this.Mode                  = Mode;
            this.Source                = Source;
            this.KnownDownloadersOnly  = KnownDownloadersOnly;
            this.store                 = Store;
            this.clock                 = Clock;
            this.log                   = Log;
            this.onRefused             = OnRefused;

            if (!Source.IsStore)
                EnsureFileLoaded();

        }

        #endregion


        #region (static) IdentityOf(Certificate)

        /// <summary>
        /// The downloader identity a client certificate claims: its Subject
        /// Common Name (SimpleName), or its full Subject where it carries no CN.
        /// </summary>
        public static String IdentityOf(X509Certificate2 Certificate)
        {

            var simpleName = Certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false)?.Trim();

            return !String.IsNullOrWhiteSpace(simpleName)
                       ? simpleName
                       : Certificate.Subject;

        }

        #endregion

        #region ValidateHandshake(Sender, Certificate, PresentedChain, Server, PolicyErrors)

        /// <summary>
        /// Hermod TLS handshake callback for the download port.
        /// </summary>
        public TLSValidationResult ValidateHandshake(Object             Sender,
                                                     X509Certificate2?  Certificate,
                                                     X509Chain?         PresentedChain,
                                                     HTTPServer         Server,
                                                     SslPolicyErrors    PolicyErrors)
        {

            if (Certificate is null)
            {

                if (Mode == DownloadClientCertificates.Optional)
                    return TLSValidationResult.Success();

                onRefused();

                log.Warning("A connection to the download port was refused: no TLS client certificate was presented.",
                            "downloadserver", "downloads", "http", "tls", "auth");

                return TLSValidationResult.Failed("A TLS client certificate is required on this download port.");

            }

            if (!ValidateCore(Certificate, PresentedChain, out var anchorThumbprint, out var problem))
            {

                onRefused();

                log.Warning($"The TLS client certificate '{Certificate.Subject}' was refused on the download port: {problem}",
                            "downloadserver", "downloads", "http", "tls", "auth");

                return TLSValidationResult.Failed(problem);

            }

            if (verifiedHandshakes.Count >= MaxCachedHandshakes)
                verifiedHandshakes.Clear();

            verifiedHandshakes[CertificateEntry.ThumbprintOf(Certificate)] = (anchorThumbprint, new DateTimeOffset(Certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero));

            return TLSValidationResult.Success();

        }

        #endregion

        #region IsStillTrusted(Certificate, out Problem)

        /// <summary>
        /// Verify on each HTTP request over an established TLS connection that
        /// the client certificate is still within its validity window and that
        /// the client CA anchor it chained to has not been switched off or
        /// removed since the handshake.
        /// </summary>
        public Boolean IsStillTrusted(X509Certificate2                  Certificate,
                                      [NotNullWhen(false)] out String?  Problem)
        {

            Problem  = null;
            var now  = clock.GetUtcNow();

            if (now < new DateTimeOffset(Certificate.NotBefore.ToUniversalTime(), TimeSpan.Zero) ||
                now > new DateTimeOffset(Certificate.NotAfter.ToUniversalTime(),  TimeSpan.Zero))
            {
                Problem = $"the client certificate '{IdentityOf(Certificate)}' is outside its validity window";
                return false;
            }

            var thumbprint = CertificateEntry.ThumbprintOf(Certificate);

            if (verifiedHandshakes.TryGetValue(thumbprint, out var verified))
            {

                var (anchors, intermediates, dispose) = LoadMaterial();

                try
                {

                    if (anchors.Any(anchor => String.Equals(CertificateEntry.ThumbprintOf(anchor), verified.AnchorThumbprint, StringComparison.OrdinalIgnoreCase)))
                        return true;

                }
                finally
                {
                    if (dispose)
                    {
                        DisposeAll(anchors);
                        DisposeAll(intermediates);
                    }
                }

            }

            // Cache miss or previous anchor removed: try building a fresh chain
            // against whatever client CAs are active now.
            if (ValidateCore(Certificate, null, out var freshAnchor, out var freshProblem))
            {
                verifiedHandshakes[thumbprint] = (freshAnchor, new DateTimeOffset(Certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero));
                return true;
            }

            Problem = freshProblem;
            return false;

        }

        #endregion

        #region ToJSON()

        public JObject ToJSON()
        {

            var (anchors, intermediates, dispose) = LoadMaterial();

            Int32   anchorCount;
            Int32   intermediateCount;
            String? problem;

            try
            {

                anchorCount        = anchors.Count;
                intermediateCount  = intermediates.Count;
                problem            = anchorCount == 0
                                         ? lastFileError ?? (Source.IsStore
                                                                 ? "The certificate store holds no client root ('clientRoot') that is switched on and valid now."
                                                                 : "The client CA file holds no valid CA certificate right now.")
                                         : lastFileError;

            }
            finally
            {
                if (dispose)
                {
                    DisposeAll(anchors);
                    DisposeAll(intermediates);
                }
            }

            return new JObject(
                       new JProperty("mode",                  Mode.AsText()),
                       new JProperty("ca",                    Source.IsStore ? WebTLSConfiguration.StoreText : "file"),
                       new JProperty("caFile",                Source.PEMFile),
                       new JProperty("anchors",               anchorCount),
                       new JProperty("intermediates",         intermediateCount),
                       new JProperty("knownDownloadersOnly",  KnownDownloadersOnly),
                       new JProperty("problem",               problem)
                   );

        }

        #endregion


        #region (private) ValidateCore(Certificate, PresentedChain, out AnchorThumbprint, out Problem)

        private Boolean ValidateCore(X509Certificate2                  Certificate,
                                     X509Chain?                        PresentedChain,
                                     out String                        AnchorThumbprint,
                                     [NotNullWhen(false)] out String?  Problem)
        {

            AnchorThumbprint  = "";
            Problem           = null;

            if (Certificate.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault()?.CertificateAuthority == true)
            {
                Problem = "a certificate authority certificate cannot authenticate a downloader";
                return false;
            }

            var extendedKeyUsage = Certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();

            if (extendedKeyUsage is not null &&
                extendedKeyUsage.EnhancedKeyUsages.Count > 0 &&
                !extendedKeyUsage.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == ClientAuthenticationOID))
            {
                Problem = "the certificate lists extended key usages, and TLS client authentication (1.3.6.1.5.5.7.3.2) is not among them";
                return false;
            }

            var (anchors, intermediates, dispose) = LoadMaterial();

            try
            {

                if (anchors.Count == 0)
                {
                    Problem = Source.IsStore
                                  ? "this download server holds no active client root ('clientRoot') in its certificate store"
                                  : $"no valid CA certificate is available from '{Source.PEMFile}'";
                    return false;
                }

                using var chain = new X509Chain();

                chain.ChainPolicy.TrustMode                    = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.DisableCertificateDownloads  = true;
                chain.ChainPolicy.RevocationMode               = X509RevocationMode.NoCheck;
                chain.ChainPolicy.RevocationFlag               = X509RevocationFlag.ExcludeRoot;
                chain.ChainPolicy.VerificationTime             = clock.GetUtcNow().UtcDateTime;
                chain.ChainPolicy.VerificationFlags            = X509VerificationFlags.IgnoreRootRevocationUnknown |
                                                                 X509VerificationFlags.IgnoreCertificateAuthorityRevocationUnknown |
                                                                 X509VerificationFlags.IgnoreEndRevocationUnknown;

                foreach (var anchor in anchors)
                    chain.ChainPolicy.CustomTrustStore.Add(anchor);

                foreach (var intermediate in intermediates)
                    chain.ChainPolicy.ExtraStore.Add(intermediate);

                if (PresentedChain is not null)
                {
                    var leafThumbprint = Certificate.Thumbprint;

                    foreach (var element in PresentedChain.ChainElements)
                        if (!String.Equals(element.Certificate.Thumbprint, leafThumbprint, StringComparison.OrdinalIgnoreCase))
                            chain.ChainPolicy.ExtraStore.Add(element.Certificate);
                }

                Boolean built;

                try
                {
                    built = chain.Build(Certificate);
                }
                catch (Exception e)
                {
                    Problem = $"the certificate chain could not be built: {e.Message}";
                    return false;
                }

                if (!built || chain.ChainElements.Count == 0)
                {
                    Problem = chain.ChainStatus.Length > 0
                                  ? String.Join("; ", chain.ChainStatus.Select(status => status.StatusInformation.Trim()).Where(text => text.Length > 0).Distinct())
                                  : "the certificate does not chain to an accepted client CA";
                    return false;
                }

                var topThumbprint  = CertificateEntry.ThumbprintOf(chain.ChainElements[^1].Certificate);
                var matchedAnchor  = anchors.FirstOrDefault(anchor => String.Equals(CertificateEntry.ThumbprintOf(anchor), topThumbprint, StringComparison.OrdinalIgnoreCase));

                if (matchedAnchor is null)
                {
                    Problem = "the certificate leads to a certificate authority that is not accepted here";
                    return false;
                }

                AnchorThumbprint = CertificateEntry.ThumbprintOf(matchedAnchor);
                return true;

            }
            finally
            {
                if (dispose)
                {
                    DisposeAll(anchors);
                    DisposeAll(intermediates);
                }
            }

        }

        #endregion

        #region (private) LoadMaterial() / EnsureFileLoaded()

        private (IReadOnlyList<X509Certificate2> Anchors,
                 IReadOnlyList<X509Certificate2> Intermediates,
                 Boolean                         DisposeAfterUse) LoadMaterial()
        {

            if (Source.IsStore)
            {

                var anchors        = new List<X509Certificate2>();
                var intermediates  = new List<X509Certificate2>();

                foreach (var entry in store.UsableFor(CertificateKind.ClientRoot, DownloadServerSettings.DownloadListener))
                    if (store.TryLoad(entry, out var cert, out _))
                        anchors.Add(cert);

                foreach (var entry in store.UsableByKind(CertificateKind.TLSIntermediate))
                    if (store.TryLoad(entry, out var cert, out _))
                        intermediates.Add(cert);

                return (anchors, intermediates, true);

            }

            EnsureFileLoaded();

            var now = clock.GetUtcNow();

            lock (fileLock)
            {

                var validAnchors        = fileAnchors.Where      (cert => IsWithinValidity(cert, now)).ToArray();
                var validIntermediates  = fileIntermediates.Where(cert => IsWithinValidity(cert, now)).ToArray();

                return (validAnchors, validIntermediates, false);

            }

        }

        private static Boolean IsWithinValidity(X509Certificate2 Certificate,
                                                DateTimeOffset   Now)

            => Now >= new DateTimeOffset(Certificate.NotBefore.ToUniversalTime(), TimeSpan.Zero) &&
               Now <= new DateTimeOffset(Certificate.NotAfter.ToUniversalTime(),  TimeSpan.Zero);

        private void EnsureFileLoaded()
        {

            var path = Source.PEMFile!;

            lock (fileLock)
            {

                var info        = new FileInfo(path);
                var exists      = info.Exists;
                var length      = exists ? info.Length           : -1;
                var writeUtc    = exists ? info.LastWriteTimeUtc : DateTime.MinValue;

                if (length == fileLength && writeUtc == fileWriteUtc && (exists || lastFileError is not null))
                    return;

                fileLength    = length;
                fileWriteUtc  = writeUtc;

                if (!exists)
                {
                    var message    = $"The client CA file '{path}' does not exist.";
                    lastFileError  = message;
                    log.Warning($"{message} {(fileAnchors.Length > 0 ? "The client CAs loaded before stay in effect." : "No client certificate can be verified until it is there.")}",
                                "downloadserver", "http", "tls", "security");
                    return;
                }

                try
                {

                    var pem         = File.ReadAllText(path);
                    var collection  = new X509Certificate2Collection();
                    collection.ImportFromPem(pem);

                    if (collection.Count == 0)
                    {
                        var message    = $"'{path}' contains no PEM certificate.";
                        lastFileError  = message;
                        log.Warning(message, "downloadserver", "http", "tls", "security");
                        return;
                    }

                    foreach (var cert in collection)
                    {
                        if (cert.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault()?.CertificateAuthority != true)
                        {
                            DisposeAll(collection);
                            var message    = $"'{cert.Subject}' in '{path}' is not a CA certificate (BasicConstraints CA=true is required).";
                            lastFileError  = message;
                            log.Warning(message, "downloadserver", "http", "tls", "security");
                            return;
                        }
                    }

                    var newAnchors        = new List<X509Certificate2>();
                    var newIntermediates  = new List<X509Certificate2>();

                    foreach (var cert in collection)
                    {

                        var selfSigned      = cert.SubjectName.RawData.AsSpan().SequenceEqual(cert.IssuerName.RawData);
                        var signedByBundle  = !selfSigned &&
                                              collection.Any(other => !ReferenceEquals(other, cert) &&
                                                                      other.SubjectName.RawData.AsSpan().SequenceEqual(cert.IssuerName.RawData));

                        if (signedByBundle)
                            newIntermediates.Add(cert);
                        else
                            newAnchors.Add(cert);

                    }

                    var oldAnchors        = fileAnchors;
                    var oldIntermediates  = fileIntermediates;

                    fileAnchors        = [.. newAnchors];
                    fileIntermediates  = [.. newIntermediates];
                    lastFileError      = null;

                    DisposeAll(oldAnchors);
                    DisposeAll(oldIntermediates);

                    log.Notice($"The download port loaded {fileAnchors.Length} client CA anchor(s) and {fileIntermediates.Length} intermediate CA(s) from '{path}'.",
                               "downloadserver", "http", "tls", "security");

                }
                catch (Exception e)
                {
                    var message    = $"The client CA file '{path}' could not be read: {e.Message}";
                    lastFileError  = message;
                    log.Warning($"{message} {(fileAnchors.Length > 0 ? "The client CAs loaded before stay in effect." : "No client certificate can be verified until it can be read.")}",
                                "downloadserver", "http", "tls", "security");
                }

            }

        }

        private static void DisposeAll(IEnumerable<X509Certificate2> Certificates)
        {
            foreach (var cert in Certificates)
            {
                try
                {
                    cert.Dispose();
                }
                catch (Exception)
                { }
            }
        }

        #endregion

        #region Dispose()

        public void Dispose()
        {
            lock (fileLock)
            {
                DisposeAll(fileAnchors);
                DisposeAll(fileIntermediates);
                fileAnchors        = [];
                fileIntermediates  = [];
            }
        }

        #endregion

    }

}
