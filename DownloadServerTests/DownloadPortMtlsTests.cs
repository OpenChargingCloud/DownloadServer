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

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using Newtonsoft.Json.Linq;

using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

#endregion

namespace cloud.charging.open.DownloadServer.Tests
{

    /// <summary>
    /// Mutual TLS (mTLS) client certificate authentication on the download port:
    /// required and optional modes, certificate store ("clientRoot" +
    /// "tlsIntermediate") and hot-reloaded PEM CA bundle sources, keep-alive
    /// revocation when a client root is switched off, EKU and CA-leaf refusal,
    /// and "knownDownloadersOnly" account enforcement.
    /// </summary>
    public class DownloadPortMtlsTests
    {

        #region Data

        private String               directory  = "";
        private DownloadServerNode?  node;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void Setup()
        {
            directory = Path.Combine(Path.GetTempPath(), "downloadserver-mtls-" + Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(directory);
        }

        [TearDown]
        public async Task TearDown()
        {

            if (node is not null)
            {
                await node.Stop();
                await node.DisposeAsync();
                node = null;
            }

            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch (Exception)
            { }

        }

        #endregion

        #region PKI & Server Helpers

        private static (X509Certificate2 Certificate, ECDsa Key) CreateRootCA(String CommonName)
        {

            var key     = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN={CommonName}", key, HashAlgorithmName.SHA256);

            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 1, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

            var cert    = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-10), DateTimeOffset.UtcNow.AddDays(30));

            return (cert, key);

        }

        private static (X509Certificate2 Certificate, ECDsa Key) CreateIssuingCA(String            CommonName,
                                                                                 X509Certificate2  IssuerCert,
                                                                                 ECDsa             IssuerKey)
        {

            var key     = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN={CommonName}", key, HashAlgorithmName.SHA256);

            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

            var serial  = RandomNumberGenerator.GetBytes(16);
            serial[0]  &= 0x7F;

            using var signer = IssuerCert.HasPrivateKey ? null : IssuerCert.CopyWithPrivateKey(IssuerKey);
            using var signed = request.Create(signer ?? IssuerCert, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(10), serial);
            var cert         = signed.CopyWithPrivateKey(key);

            return (cert, key);

        }

        private static X509Certificate2 CreateServerIdentityPkcs12(String CommonName = "downloads.test")
        {

            using var key     = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request       = new CertificateRequest($"CN={CommonName}", key, HashAlgorithmName.SHA256);

            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid("1.3.6.1.5.5.7.3.1") ], false));

            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(CommonName);
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());

            using var cert    = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(7));

            return LoadHandshakeIdentity(cert.Export(X509ContentType.Pkcs12));

        }

        private static X509Certificate2 CreateClientLeaf(String            CommonName,
                                                         X509Certificate2  IssuerCert,
                                                         ECDsa             IssuerKey,
                                                         String?           EkuOid  = DownloadPortClientTrust.ClientAuthenticationOID)
        {

            using var key     = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request       = new CertificateRequest($"CN={CommonName}", key, HashAlgorithmName.SHA256);

            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));

            if (EkuOid is not null)
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid(EkuOid) ], false));

            var serial  = RandomNumberGenerator.GetBytes(16);
            serial[0]  &= 0x7F;

            using var signer  = IssuerCert.HasPrivateKey ? null : IssuerCert.CopyWithPrivateKey(IssuerKey);
            using var signed  = request.Create(signer ?? IssuerCert, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(5), serial);
            using var withKey = signed.CopyWithPrivateKey(key);

            return LoadHandshakeIdentity(withKey.Export(X509ContentType.Pkcs12));

        }

        /// <summary>
        /// Round-trip through PKCS#12 with UserKeySet on Windows so SChannel
        /// can present the private key during TLS client authentication.
        /// </summary>
        private static X509Certificate2 LoadHandshakeIdentity(Byte[] Pkcs12)

            => X509CertificateLoader.LoadPkcs12(
                   Pkcs12,
                   null,
                   OperatingSystem.IsWindows()
                       ? X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable
                       : X509KeyStorageFlags.EphemeralKeySet
               );

        private async Task<DownloadServerNode> StartNode(JObject                      DownloadSection,
                                                         Action<DownloadServerNode>?  BeforeStart     = null,
                                                         JObject?                     SignInsSection  = null)
        {

            node = await TestPorts.StartedOnFreshPorts(() => {

                       DownloadSection["httpListen"] = "127.0.0.1";
                       DownloadSection["httpPort"]   = TestPorts.Free().ToUInt16();

                       var configFile = Path.Combine(directory, WWCPConfigFile.DefaultFileName);
                       var rootJson   = new JObject(
                                            new JProperty("nts",  JObject.Parse("""{ "groups": { "legal": { "enabled": false } } }""")),
                                            new JProperty("ssh",  JObject.Parse("""{ "enabled": false }""")),
                                            new JProperty(DownloadServerSettings.SectionName, DownloadSection)
                                        );

                       if (SignInsSection is not null)
                           rootJson["signIns"] = SignInsSection;

                       File.WriteAllText(configFile, rootJson.ToString());

                       var created = new DownloadServerNode(HTTPPort:          TestPorts.Free(),
                                                            AccountsPath:      Path.Combine(directory, "accounts"),
                                                            ConfigFile:        new WWCPConfigFile(configFile),
                                                            CertificatesPath:  Path.Combine(directory, "certificates"),
                                                            LogToConsole:      false,
                                                            BridgeDebugLog:    false);

                       BeforeStart?.Invoke(created);

                       return created;

                   });

            return node;

        }

        private static HttpClient HttpsClient(DownloadServerNode  Node,
                                              X509Certificate2?   ClientCertificate  = null,
                                              String?             BasicUser          = null,
                                              String?             BasicPassword      = null)
        {

            var handler = new SocketsHttpHandler();
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;

            if (ClientCertificate is not null)
            {
                handler.SslOptions.ClientCertificates = [ ClientCertificate ];
                handler.SslOptions.LocalCertificateSelectionCallback = (_, _, _, _, _) => ClientCertificate;
            }

            var client = new HttpClient(handler) {
                             BaseAddress  = new Uri($"https://127.0.0.1:{Node.Settings.HTTPPort}/"),
                             Timeout      = TimeSpan.FromSeconds(15)
                         };

            if (BasicUser is not null && BasicPassword is not null)
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                                                                                           Convert.ToBase64String(Encoding.UTF8.GetBytes($"{BasicUser}:{BasicPassword}")));

            return client;

        }

        private static async Task WaitForDownloads(DownloadServerNode Node, Int32 Expected)
        {
            for (var i = 0; i < 100 && Node.Downloads.Count < Expected; i++)
                await Task.Delay(30);

            Assert.That(Node.Downloads.Count, Is.EqualTo(Expected));
        }

        #endregion


        #region Required mTLS via CertificateStore (clientRoot + tlsIntermediate) and live revocation on keep-alive

        [Test]
        public async Task MtlsRequired_WithStoreClientRootAndIntermediate_AuthenticatesByCN_RefusesInvalidClients_AndRevokesKeepAliveWhenRootDisabled()
        {

            var (rootCA,    rootKey)     = CreateRootCA   ("Fleet Client Root CA");
            var (issuingCA, issuingKey)  = CreateIssuingCA("Fleet Chargers Issuing CA", rootCA, rootKey);
            var (otherCA,   otherKey)    = CreateRootCA   ("Stranger Root CA");

            using var _r  = rootCA;     using var _rk = rootKey;
            using var _i  = issuingCA;  using var _ik = issuingKey;
            using var _o  = otherCA;    using var _ok = otherKey;

            using var serverIdentity     = CreateServerIdentityPkcs12();
            using var stationCert        = CreateClientLeaf("CS001", issuingCA, issuingKey);
            using var strangerCert       = CreateClientLeaf("CS999", otherCA,   otherKey);
            using var serverOnlyEkuCert  = CreateClientLeaf("CS-EKU", issuingCA, issuingKey, EkuOid: "1.3.6.1.5.5.7.3.1");

            CertificateEntry? importedRoot = null;

            var server = await StartNode(
                             JObject.Parse("""
                             {
                                 "tls": {
                                     "certificate":        "store",
                                     "clientCertificates": "required",
                                     "clientCA":           "store"
                                 }
                             }
                             """),
                             created => {
                                 Assert.That(created.Certificates.Import(serverIdentity.Export(X509ContentType.Pkcs12),
                                                                         CertificateKind.TLSServerIdentity,
                                                                         null,
                                                                         "Download server",
                                                                         [ DownloadServerSettings.DownloadListener ],
                                                                         out _, out var err1), Is.True, err1);

                                 Assert.That(created.Certificates.Import(Encoding.ASCII.GetBytes(rootCA.ExportCertificatePem()),
                                                                         CertificateKind.ClientRoot,
                                                                         null,
                                                                         "Fleet Root",
                                                                         out importedRoot, out var err2), Is.True, err2);

                                 Assert.That(created.Certificates.Import(Encoding.ASCII.GetBytes(issuingCA.ExportCertificatePem()),
                                                                         CertificateKind.TLSIntermediate,
                                                                         null,
                                                                         "Fleet Issuing CA",
                                                                         out _, out var err3), Is.True, err3);
                             });

            var expectedBytes = Encoding.UTF8.GetBytes("signed-firmware-image-v4.2.1");
            await File.WriteAllBytesAsync(Path.Combine(server.DirectoryOf("firmware"), "station-4.2.1.bin"), expectedBytes);

            var mtlsStatus = server.StatusJSON()["http"]!["clientCertificates"]!;
            Assert.Multiple(() => {
                Assert.That(mtlsStatus["mode"]!.Value<String>(),          Is.EqualTo("required"));
                Assert.That(mtlsStatus["ca"]!.Value<String>(),            Is.EqualTo("store"));
                Assert.That(mtlsStatus["anchors"]!.Value<Int32>(),        Is.EqualTo(1));
                Assert.That(mtlsStatus["intermediates"]!.Value<Int32>(),  Is.EqualTo(1));
                Assert.That(mtlsStatus["problem"]!.Type,                  Is.EqualTo(JTokenType.Null));
            });

            // 1. Valid client leaf (without sending the intermediate on the wire - built via TLSIntermediate -> ClientRoot), NO Basic Auth!
            using var validClient = HttpsClient(server, stationCert);
            var okResponse        = await validClient.GetAsync("firmware/station-4.2.1.bin");

            Assert.That(okResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await okResponse.Content.ReadAsByteArrayAsync(), Is.EqualTo(expectedBytes));

            await WaitForDownloads(server, 1);
            Assert.That(server.Downloads.Latest?.Downloader, Is.EqualTo("CS001"));

            // 2. No client certificate presented -> refused at TLS handshake.
            using var noCertClient = HttpsClient(server);
            await Assert.ThrowsAsync<HttpRequestException>(() => noCertClient.GetAsync("firmware/station-4.2.1.bin"));

            // 3. Client certificate signed by an untrusted CA -> refused at TLS handshake.
            using var strangerClient = HttpsClient(server, strangerCert);
            await Assert.ThrowsAsync<HttpRequestException>(() => strangerClient.GetAsync("firmware/station-4.2.1.bin"));

            // 4. Client certificate with serverAuth-only EKU -> refused at TLS handshake.
            using var wrongEkuClient = HttpsClient(server, serverOnlyEkuCert);
            await Assert.ThrowsAsync<HttpRequestException>(() => wrongEkuClient.GetAsync("firmware/station-4.2.1.bin"));

            Assert.That(server.HTTPDownloadsRefused, Is.GreaterThanOrEqualTo(3));

            // 5. Switching off the clientRoot in the certificate store cuts off even the already-open HTTP keep-alive connection!
            Assert.That(server.Certificates.SetActive(importedRoot!.Id, CertificateKind.ClientRoot, false, out _, out var disableErr), Is.True, disableErr);

            var afterDisable = await validClient.GetAsync("firmware/station-4.2.1.bin");
            Assert.That(afterDisable.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        }

        #endregion

        #region Optional mTLS with hot-reloaded PEM CA bundle alongside HTTP Basic Auth

        [Test]
        public async Task MtlsOptional_WithPemCaFile_AllowsValidCertOrBasicAuth_RefusesUntrustedCert_AndHotReloadsCaFile()
        {

            var (ca1, key1) = CreateRootCA("Yard CA 1");
            var (ca2, key2) = CreateRootCA("Yard CA 2");

            using var _c1 = ca1; using var _k1 = key1;
            using var _c2 = ca2; using var _k2 = key2;

            using var serverIdentity = CreateServerIdentityPkcs12();
            using var certFromCa1    = CreateClientLeaf("CS-CA1", ca1, key1);
            using var certFromCa2    = CreateClientLeaf("CS-CA2", ca2, key2);

            var serverPemPath = Path.Combine(directory, "server.pem");
            var clientCaPath  = Path.Combine(directory, "client-ca.pem");

            using (var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            {
                var req = new CertificateRequest("CN=downloads.test", serverKey, HashAlgorithmName.SHA256);
                req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid("1.3.6.1.5.5.7.3.1") ], false));
                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName("downloads.test");
                san.AddIpAddress(IPAddress.Loopback);
                req.CertificateExtensions.Add(san.Build());
                using var selfSigned = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));
                await File.WriteAllTextAsync(serverPemPath, selfSigned.ExportCertificatePem() + "\n" + serverKey.ExportPkcs8PrivateKeyPem() + "\n");
            }

            // Initially trust only CA 1.
            await File.WriteAllTextAsync(clientCaPath, ca1.ExportCertificatePem() + "\n");

            var server = await StartNode(JObject.Parse("""
                             {
                                 "tls": {
                                     "certificate":        { "fullchain": "server.pem" },
                                     "clientCertificates": "optional",
                                     "clientCA":           "client-ca.pem"
                                 }
                             }
                             """));

            await File.WriteAllBytesAsync(Path.Combine(server.DirectoryOf("firmware"), "fw.bin"), [ 10, 20, 30, 40 ]);
            var basicDownloader = await server.AddDownloader("CS-BASIC", null, "test");

            // 1. Client with valid CA1 certificate needs no Basic Auth password.
            using (var mtlsClient = HttpsClient(server, certFromCa1))
            {
                var resp = await mtlsClient.GetAsync("firmware/fw.bin");
                Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            // 2. Client without a certificate falls back cleanly to HTTP Basic Auth.
            using (var basicClient = HttpsClient(server, null, "CS-BASIC", basicDownloader.Password))
            {
                var resp = await basicClient.GetAsync("firmware/fw.bin");
                Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            // 3. Client without a certificate and without Basic Auth gets 401 Unauthorized.
            using (var anonClient = HttpsClient(server))
            {
                var resp = await anonClient.GetAsync("firmware/fw.bin");
                Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            }

            // 4. Client presenting an untrusted CA2 certificate is refused at handshake even if it also carries valid Basic Auth!
            using (var untrustedWithBasic = HttpsClient(server, certFromCa2, "CS-BASIC", basicDownloader.Password))
            {
                await Assert.ThrowsAsync<HttpRequestException>(() => untrustedWithBasic.GetAsync("firmware/fw.bin"));
            }

            // 5. Hot-reload client-ca.pem to add CA2 -> certFromCa2 now succeeds without restarting the server!
            await File.WriteAllTextAsync(clientCaPath, ca1.ExportCertificatePem() + "\n" + ca2.ExportCertificatePem() + "\n");
            File.SetLastWriteTimeUtc(clientCaPath, DateTime.UtcNow.AddSeconds(2));

            using (var reloadedClient = HttpsClient(server, certFromCa2))
            {
                var resp = await reloadedClient.GetAsync("firmware/fw.bin");
                Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            await WaitForDownloads(server, 3);
            Assert.That(server.Downloads.All.Select(d => d.Downloader),
                        Is.EqualTo(new[] { "CS-CA1", "CS-BASIC", "CS-CA2" }));

        }

        #endregion

        #region knownDownloadersOnly enforces active downloader account matching CN

        [Test]
        public async Task MtlsKnownDownloadersOnly_RequiresActiveDownloaderAccountMatchingCommonName()
        {

            var (ca, caKey) = CreateRootCA("Strict Fleet CA");
            using var _c    = ca;
            using var _k    = caKey;

            using var serverIdentity = CreateServerIdentityPkcs12();
            using var knownCert      = CreateClientLeaf("CS-KNOWN",   ca, caKey);
            using var unknownCert    = CreateClientLeaf("CS-UNKNOWN", ca, caKey);

            var server = await StartNode(
                             JObject.Parse("""
                             {
                                 "tls": {
                                     "certificate":          "store",
                                     "clientCertificates":   "required",
                                     "knownDownloadersOnly": true
                                 }
                             }
                             """),
                             created => {
                                 created.Certificates.Import(serverIdentity.Export(X509ContentType.Pkcs12),
                                                             CertificateKind.TLSServerIdentity, null, "Download",
                                                             [ DownloadServerSettings.DownloadListener ], out _, out _);
                                 created.Certificates.Import(Encoding.ASCII.GetBytes(ca.ExportCertificatePem()),
                                                             CertificateKind.ClientRoot, null, "Fleet CA", out _, out _);
                             });

            await File.WriteAllBytesAsync(Path.Combine(server.DirectoryOf("firmware"), "fw.bin"), [ 1, 2, 3 ]);

            // Unknown CN -> 403 Forbidden despite valid CA signature.
            using (var unknownClient = HttpsClient(server, unknownCert))
            {
                var resp = await unknownClient.GetAsync("firmware/fw.bin");
                Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            }

            // Provision downloader account CS-KNOWN -> 200 OK.
            Assert.That((await server.AddDownloader("CS-KNOWN", "Yard Charger", "test")).Outcome,
                        Is.EqualTo(DownloaderChangeOutcome.Changed));

            using (var knownClient = HttpsClient(server, knownCert))
            {
                var ok = await knownClient.GetAsync("firmware/fw.bin");
                Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.OK));

                // Remove CS-KNOWN from the downloader role -> 403 Forbidden immediately!
                Assert.That((await server.RemoveDownloader("CS-KNOWN", "test")).Outcome,
                            Is.EqualTo(DownloaderChangeOutcome.Changed));

                var revoked = await knownClient.GetAsync("firmware/fw.bin");
                Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            }

        }

        #endregion

        #region DownloadTLSConfiguration parsing, overlay and validation

        [Test]
        public void DownloadTLSConfiguration_ParsesOverlaysAndRejectsInvalidValues()
        {

            Assert.That(DownloadServerSettings.TryParse(JObject.Parse("""
                {
                    "tls": {
                        "certificate":          "store",
                        "clientCertificates":   "required",
                        "clientCA":             "fleet-ca.pem",
                        "knownDownloadersOnly": true
                    }
                }
                """), out var parsed, out var error), Is.True, error);

            var tlsJson = parsed!.ToJSON()["tls"]!;
            Assert.Multiple(() => {
                Assert.That(parsed.TLS?.EffectiveClientCertificates,          Is.EqualTo(DownloadClientCertificates.Required));
                Assert.That(parsed.TLS?.EffectiveClientCA.PEMFile,            Is.EqualTo("fleet-ca.pem"));
                Assert.That(parsed.TLS?.RequiresDownloaderAccount,            Is.True);
                Assert.That(tlsJson["clientCertificates"]!.Value<String>(),   Is.EqualTo("required"));
                Assert.That(tlsJson["clientCA"]!.Value<String>(),             Is.EqualTo("fleet-ca.pem"));
                Assert.That(tlsJson["knownDownloadersOnly"]!.Value<Boolean>(), Is.True);
            });

            // Boolean shorthand for clientCertificates.
            Assert.That(DownloadServerSettings.TryParse(JObject.Parse("""{ "tls": { "clientCertificates": true } }"""), out var boolTrue, out error), Is.True, error);
            Assert.That(boolTrue!.TLS?.EffectiveClientCertificates, Is.EqualTo(DownloadClientCertificates.Required));

            // CLI overlay keeps file's server certificate while turning mTLS on.
            var overlaid = new DownloadTLSConfiguration(ClientCertificates: DownloadClientCertificates.Optional).Over(parsed.TLS);
            Assert.Multiple(() => {
                Assert.That(overlaid.Certificate?.IsStore,        Is.True);
                Assert.That(overlaid.EffectiveClientCertificates, Is.EqualTo(DownloadClientCertificates.Optional));
                Assert.That(overlaid.EffectiveClientCA.PEMFile,   Is.EqualTo("fleet-ca.pem"));
            });

            Assert.That(DownloadServerSettings.TryParse(JObject.Parse("""{ "tls": { "clientCertificates": "sometimes" } }"""), out _, out error), Is.False);
            Assert.That(error, Does.Contain("clientCertificates"));

            Assert.That(DownloadServerSettings.TryParse(JObject.Parse("""{ "tls": { "clientCA": 123 } }"""), out _, out error), Is.False);
            Assert.That(error, Does.Contain("clientCA"));

            Assert.That(DownloadServerSettings.TryParse(JObject.Parse("""{ "tls": { "unknownKey": true } }"""), out _, out error), Is.False);
            Assert.That(error, Does.Contain("unknownKey"));

        }

        #endregion

        #region HTTP Basic Auth brute-force brake on the download port

        [Test]
        public async Task HttpBasicAuthBruteForceBrake_HoldsBackGuessingAddressWith429_IgnoresInitialChallenges_AndLeavesMtlsUnblocked()
        {

            var (ca, caKey)          = CreateRootCA("Brake Test CA");
            using var _c             = ca;
            using var _k             = caKey;

            using var serverIdentity = CreateServerIdentityPkcs12();
            using var mtlsCert       = CreateClientLeaf("CS-MTLS-CLEAN", ca, caKey);

            var server = await StartNode(
                             JObject.Parse("""
                             {
                                 "tls": {
                                     "certificate":        "store",
                                     "clientCertificates": "optional"
                                 }
                             }
                             """),
                             created => {
                                 created.Certificates.Import(serverIdentity.Export(X509ContentType.Pkcs12),
                                                             CertificateKind.TLSServerIdentity, null, "Download",
                                                             [ DownloadServerSettings.DownloadListener ], out _, out _);
                                 created.Certificates.Import(Encoding.ASCII.GetBytes(ca.ExportCertificatePem()),
                                                             CertificateKind.ClientRoot, null, "Fleet CA", out _, out _);
                             },
                             SignInsSection: JObject.Parse("""{ "maxFailedPerMinute": 3 }"""));

            await File.WriteAllBytesAsync(Path.Combine(server.DirectoryOf("firmware"), "fw.bin"), [ 7, 8, 9 ]);
            var made = await server.AddDownloader("CS-BRAKE", null, "test");

            // 1. Unauthenticated RFC 7235 challenges (no Authorization header) are not password guesses and never trip the brake.
            for (var i = 0; i < 6; i++)
            {
                using var challengeClient = HttpsClient(server);
                var challenge             = await challengeClient.GetAsync("firmware/fw.bin");
                Assert.That(challenge.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            }

            using (var validBefore = HttpsClient(server, null, "CS-BRAKE", made.Password))
            {
                var ok = await validBefore.GetAsync("firmware/fw.bin");
                Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            // 2. Three failed HTTP Basic Auth attempts across distinct TCP connections trip the IP-based SignInBrake.
            for (var guess = 1; guess <= 3; guess++)
            {
                using var wrongClient = HttpsClient(server, null, "CS-BRAKE", $"Wrong-Password-{guess}");
                var wrong             = await wrongClient.GetAsync("firmware/fw.bin");
                Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            }

            // 3. Once braked, even the right password from this IP is answered with 429 Too Many Requests + Retry-After: 60.
            using (var heldBackClient = HttpsClient(server, null, "CS-BRAKE", made.Password))
            {
                var braked = await heldBackClient.GetAsync("firmware/fw.bin");
                Assert.Multiple(() => {
                    Assert.That(braked.StatusCode,                         Is.EqualTo(HttpStatusCode.TooManyRequests));
                    Assert.That(braked.Headers.RetryAfter?.Delta,          Is.EqualTo(TimeSpan.FromSeconds(60)));
                });
            }

            // 4. Pure mTLS client certificate authentication (no Authorization header) is no guess and still downloads!
            using (var mtlsClient = HttpsClient(server, mtlsCert))
            {
                var mtlsOk = await mtlsClient.GetAsync("firmware/fw.bin");
                Assert.That(mtlsOk.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            // 5. Switching the brake off lets HTTP Basic Auth through again.
            server.SignInBrake.MaxFailedPerMinute = 0;
            using (var unbrakedClient = HttpsClient(server, null, "CS-BRAKE", made.Password))
            {
                var unbraked = await unbrakedClient.GetAsync("firmware/fw.bin");
                Assert.That(unbraked.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

        }

        #endregion

    }

}
