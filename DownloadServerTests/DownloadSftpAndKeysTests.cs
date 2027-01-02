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
using System.Security.Cryptography;
using System.Text;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.Mail;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Client;
using org.GraphDefined.Vanaheimr.Hermod.SSH.SFTP;

using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

using cloud.charging.open.DownloadServer.CommandLine;

#endregion

namespace cloud.charging.open.DownloadServer.Tests
{

    /// <summary>
    /// Files published and fetched over SFTP, SSH keys in the downloader
    /// workflow (JSON API and CLI), role isolation of logs and the SSH command
    /// line, and streamed single-PUT uploads beyond Hermod's buffered limit.
    /// </summary>
    public class DownloadSftpAndKeysTests
    {

        #region Data

        private String               directory  = "";
        private DownloadServerNode?  node;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void Setup()
        {
            directory = Path.Combine(Path.GetTempPath(), "downloadserver-sftp-" + Guid.NewGuid().ToString("N")[..12]);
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

        #region Helpers

        private async Task<DownloadServerNode> Started(Boolean PasswordsOverSSH = false)
        {

            node = await TestPorts.StartedOnFreshPorts(() => {

                       var logDir = Path.Combine(directory, "logs");
                       Directory.CreateDirectory(logDir);

                       File.WriteAllText(Path.Combine(directory, WWCPConfigFile.DefaultFileName),
                                         new JObject(
                                             new JProperty("nts",  JObject.Parse("""{ "groups": { "legal": { "enabled": false } } }""")),
                                             new JProperty("ssh",  new JObject(
                                                                       new JProperty("enabled",    true),
                                                                       new JProperty("port",       TestPorts.Free().ToUInt16()),
                                                                       new JProperty("sftp",       true),
                                                                       new JProperty("passwords",  PasswordsOverSSH)
                                                                   )),
                                             new JProperty(DownloadServerSettings.SectionName, new JObject(
                                                               new JProperty("httpListen", "127.0.0.1"),
                                                               new JProperty("httpPort",   TestPorts.Free().ToUInt16()),
                                                               new JProperty("areas",      new JArray("firmware", "packages"))
                                                           ))
                                         ).ToString());

                       return new DownloadServerNode(HTTPPort:          TestPorts.Free(),
                                                     AccountsPath:      Path.Combine(directory, "accounts"),
                                                     ConfigFile:        new WWCPConfigFile(Path.Combine(directory, WWCPConfigFile.DefaultFileName)),
                                                     CertificatesPath:  Path.Combine(directory, "certificates"),
                                                     LogPath:           logDir,
                                                     LogToConsole:      false,
                                                     BridgeDebugLog:    false);

                   });

            return node;

        }

        private async Task<User> MakeAccountInRole(DownloadServerNode Server,
                                                   String             Id,
                                                   String             Role,
                                                   String             Password)
        {

            var orgId = Organization_Id.Parse(Server.Kind.Organization);
            Assert.That(Server.ExtAPI.TryGetOrganization(orgId, out var org) && org is Organization, Is.True);

            var created = await Server.ExtAPI.CreateUser(
                                    User_Id.Parse(Id),
                                    I18NString.Create(Languages.en, Id),
                                    SimpleEMailAddress.Parse($"{Id}@localhost"),
                                    User2OrganizationEdgeLabel.IsMember,
                                    (Organization) org!,
                                    Password:                  Password,
                                    SkipDefaultNotifications:  true,
                                    SkipNewUserEMail:          true,
                                    SkipNewUserNotifications:  true,
                                    AcceptedEULA:              DateTimeOffset.UtcNow.AddSeconds(-1),
                                    IsAuthenticated:           true
                                );

            Assert.That(created, Is.InstanceOf<User>());
            Assert.That(Server.ExtAPI.TryGetUserGroup(UserGroup_Id.Parse(Role), out var group) && group is UserGroup, Is.True);

            await Server.ExtAPI.AddUserToUserGroup((User) created!, User2UserGroupEdgeLabel.IsMember, (UserGroup) group!);

            return (User) created!;

        }

        private static Task<SSHClient> ConnectSSH(DownloadServerNode Server,
                                                  String             Username,
                                                  ISshHostKey        Key)

            => SSHClient.Connect("127.0.0.1",
                                 Server.SSHPort!.Value,
                                 new SSHClientOptions {
                                     Username       = User_Id.Parse(Username),
                                     VerifyHostKey  = blob => Server.SSHHostKey == $"ssh-ed25519 {SshFingerprint.Sha256(blob)}",
                                     Credentials    = [ Key ]
                                 }).AsTask();

        private static async Task<HttpClient> SignedInWebClient(DownloadServerNode Server,
                                                                String             Login,
                                                                String             Password)
        {

            var handler  = new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer() };
            var baseUri  = new Uri($"http://127.0.0.1:{Server.HTTPPort}/");
            var client   = new HttpClient(handler) { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(30) };

            client.DefaultRequestHeaders.Add("Origin", baseUri.ToString().TrimEnd('/'));

            using var login = await client.PostAsync("ext/login",
                                                     new FormUrlEncodedContent([
                                                         new KeyValuePair<String, String>("login",    Login),
                                                         new KeyValuePair<String, String>("password", Password)
                                                     ]));

            Assert.That(login.StatusCode, Is.EqualTo(HttpStatusCode.Created));

            return client;

        }

        private static async Task<SftpStatusCode?> SftpRefusal(Func<Task> Operation)
        {
            try
            {
                await Operation();
                return null;
            }
            catch (SftpException refused)
            {
                return refused.Code;
            }
        }

        #endregion


        #region SFTP publishing, SFTP downloading (whole and resumed), and log/shell isolation

        [Test]
        public async Task APublisherPublishesOverSFTP_AndADownloaderFetchesWithItsSSHKey_WithoutSeeingLogsOrAShell()
        {

            var server         = await Started(PasswordsOverSSH: false);

            var adminPassword  = "Admin-Test-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10));
            var adminAccount   = server.ExtAPI.Users.First(u => u.Id == WWCPNode.DefaultAdminUser);
            await server.ExtAPI.ChangePassword([ adminAccount ], adminPassword, SuppressNotifications: true);

            using var adminWeb = await SignedInWebClient(server, WWCPNode.DefaultAdminUser.ToString(), adminPassword);

            // 1. A publisher with an SSH key uploads a firmware image over SFTP.
            var publisherPass  = "Pipeline-Test-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10));
            var publisher      = await MakeAccountInRole(server, "pipeline", DownloadServerAccess.Publisher.Name, publisherPass);
            var publisherKey   = SshHostKey.GenerateEd25519();
            await server.ExtAPI.AddSSHKey(publisher, SshPublicKey.FromHostKey(publisherKey, "ci@build").ToAuthorizedKeyLine());

            var publishedFiles = new List<OfferedFile>();
            var removedFiles   = new List<(String Area, String Name)>();
            server.OnPublished += (file, _)       => publishedFiles.Add(file);
            server.OnRemoved   += (area, name, _) => removedFiles.Add((area, name));

            var firmwareBytes  = RandomNumberGenerator.GetBytes(96 * 1024);
            var expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(firmwareBytes));

            await using (var pubSsh  = await ConnectSSH(server, "pipeline", publisherKey))
            await using (var pubSftp = await pubSsh.OpenSFTPClient())
            {

                var pubRoot = (await pubSftp.ListDirectoryAsync("/")).Select(e => e.Name).ToArray();
                Assert.That(pubRoot, Does.Contain("firmware").And.Not.Contain("logs"),
                            "a publisher must not see /logs over SFTP");
                Assert.That(await SftpRefusal(async () => await pubSftp.ListDirectoryAsync("/logs")),
                            Is.EqualTo(SftpStatusCode.PermissionDenied));

                await pubSftp.UploadAsync("/firmware/station-5.0.0.bin", firmwareBytes);

            }

            Assert.That(publishedFiles, Has.Count.EqualTo(1));
            Assert.That(publishedFiles[0].SHA256, Is.EqualTo(expectedSha256));

            // Nor may a publisher read /api/v1/logs or open /api/v1/events.
            using (var pubWeb = await SignedInWebClient(server, "pipeline", publisherPass))
            {
                Assert.That((await pubWeb.GetAsync("api/v1/logs")).StatusCode,   Is.EqualTo(HttpStatusCode.Forbidden));
                Assert.That((await pubWeb.GetAsync("api/v1/events")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            }

            // 2. Make a downloader over the JSON API with an SSH key right away.
            var stationKey     = SshHostKey.GenerateEd25519();
            var stationPubLine = SshPublicKey.FromHostKey(stationKey, "cs001@yard").ToAuthorizedKeyLine();
            var stationFp      = SshFingerprint.Sha256(stationKey.PublicKeyBlob);

            using var createResp = await adminWeb.PostAsync("api/v1/downloadServer/downloaders",
                                                            new StringContent(new JObject(
                                                                                  new JProperty("id",          "CS001"),
                                                                                  new JProperty("name",        "Yard Charger 1"),
                                                                                  new JProperty("sshKey",      stationPubLine),
                                                                                  new JProperty("sshKeyLabel", "Modem 2026")
                                                                              ).ToString(),
                                                                              Encoding.UTF8,
                                                                              "application/json"));

            var createdJson    = JObject.Parse(await createResp.Content.ReadAsStringAsync());

            Assert.That(createResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), createdJson.ToString());
            Assert.That(createdJson["downloaders"]![0]!["sshKeys"]![0]!["fingerprint"]!.Value<String>(), Is.EqualTo(stationFp));
            Assert.That(createdJson["downloaders"]![0]!["sshKeys"]![0]!["label"]!.Value<String>(),       Is.EqualTo("Modem 2026"));

            // 3. The downloader fetches whole and from an offset over SFTP, and is refused writes, /logs, and an SSH shell.
            await using (var csSsh  = await ConnectSSH(server, "CS001", stationKey))
            {

                await using (var csSftp = await csSsh.OpenSFTPClient())
                {

                    var csRoot = (await csSftp.ListDirectoryAsync("/")).Select(e => e.Name).ToArray();
                    Assert.That(csRoot, Does.Contain("firmware").And.Not.Contain("logs"),
                                "a downloader must not see /logs over SFTP");
                    Assert.That(await SftpRefusal(async () => await csSftp.ListDirectoryAsync("/logs")),
                                Is.EqualTo(SftpStatusCode.PermissionDenied));

                    var whole = await csSftp.DownloadAsync("/firmware/station-5.0.0.bin");
                    Assert.That(whole, Is.EqualTo(firmwareBytes));

                    // Resumed SFTP read from byte 40_000 on.
                    await using (var partial = await csSftp.OpenFileStreamAsync("/firmware/station-5.0.0.bin", SftpOpenFlags.Read))
                    {
                        partial.Seek(40_000, SeekOrigin.Begin);
                        using var restBuffer = new MemoryStream();
                        await partial.CopyToAsync(restBuffer);
                        Assert.That(restBuffer.ToArray(), Is.EqualTo(firmwareBytes[40_000..]));
                    }

                    Assert.That(await SftpRefusal(async () => await csSftp.UploadAsync("/firmware/evil.bin", [ 1, 2, 3 ])),
                                Is.EqualTo(SftpStatusCode.PermissionDenied));
                    Assert.That(await SftpRefusal(async () => await csSftp.RemoveAsync("/firmware/station-5.0.0.bin")),
                                Is.EqualTo(SftpStatusCode.PermissionDenied));

                }

                // A downloader is refused an interactive command line over SSH.
                await using var shell = await csSsh.OpenShell(new SshPty("xterm", new SshWindowSize(80, 24), new Dictionary<Byte, UInt32>()));
                var output            = new StringBuilder();
                var buf               = new Byte[1024];
                Int32 n;
                while ((n = await shell.Output.ReadAsync(buf)) > 0)
                    output.Append(Encoding.UTF8.GetString(buf, 0, n));

                Assert.That(await shell.ExitStatus.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(1));
                Assert.That(output.ToString(), Does.Contain("is a downloader"));

            }

            // Both SFTP downloads are recorded (200 whole, 206 from byte 40_000 on).
            Assert.That(server.Downloads.Count, Is.EqualTo(2));
            Assert.That(server.Downloads.All.Select(d => (d.Protocol, d.Downloader, d.Status, d.FirstByte, d.Bytes, d.ToTheEnd)),
                        Is.EqualTo(new[] {
                            (DownloadProtocol.SFTP, "CS001", 200, 0L,      (Int64) firmwareBytes.Length,          true),
                            (DownloadProtocol.SFTP, "CS001", 206, 40_000L, (Int64) firmwareBytes.Length - 40_000, true)
                        }));

            // 4. Publisher removes the file over SFTP: removed, and downloads stay recorded.
            await using (var pubSsh  = await ConnectSSH(server, "pipeline", publisherKey))
            await using (var pubSftp = await pubSsh.OpenSFTPClient())
            {
                await pubSftp.RemoveAsync("/firmware/station-5.0.0.bin");
            }

            Assert.That(removedFiles,           Is.EqualTo(new[] { ("firmware", "station-5.0.0.bin") }));
            Assert.That(server.Files(null),     Is.Empty);
            Assert.That(server.Downloads.Count, Is.EqualTo(2));

        }

        #endregion

        #region Downloader SSH key lifecycle over JSON API and CLI

        [Test]
        public async Task DownloaderSSHKeys_AreManagedOverTheJSONAPI_AndAtTheCommandLine()
        {

            var server         = await Started(PasswordsOverSSH: false);

            var adminPassword  = "Admin-Test-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10));
            var adminAccount   = server.ExtAPI.Users.First(u => u.Id == WWCPNode.DefaultAdminUser);
            await server.ExtAPI.ChangePassword([ adminAccount ], adminPassword, SuppressNotifications: true);

            using var adminWeb = await SignedInWebClient(server, WWCPNode.DefaultAdminUser.ToString(), adminPassword);

            await server.AddDownloader("CS002", "North Charger", "test");

            // Private keys are refused.
            using (var badResp = await adminWeb.PostAsync("api/v1/downloadServer/downloaders/sshKeys",
                                                          new StringContent(new JObject(
                                                                                new JProperty("id",  "CS002"),
                                                                                new JProperty("key", "-----BEGIN OPENSSH PRIVATE KEY-----\nabc\n-----END OPENSSH PRIVATE KEY-----")
                                                                            ).ToString(),
                                                                            Encoding.UTF8,
                                                                            "application/json")))
            {
                Assert.That(badResp.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            }

            var key1   = SshHostKey.GenerateEd25519();
            var line1  = SshPublicKey.FromHostKey(key1, "key1").ToAuthorizedKeyLine();
            var fp1    = SshFingerprint.Sha256(key1.PublicKeyBlob);

            // Add over JSON API.
            using (var addResp = await adminWeb.PostAsync("api/v1/downloadServer/downloaders/sshKeys",
                                                          new StringContent(new JObject(
                                                                                new JProperty("id",    "CS002"),
                                                                                new JProperty("key",   line1),
                                                                                new JProperty("label", "Primary")
                                                                            ).ToString(),
                                                                            Encoding.UTF8,
                                                                            "application/json")))
            {
                Assert.That(addResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            // Switch off -> SFTP sign-in refused.
            using (var offResp = await adminWeb.PostAsync("api/v1/downloadServer/downloaders/sshKeys/switch",
                                                          new StringContent(new JObject(
                                                                                new JProperty("id",          "CS002"),
                                                                                new JProperty("fingerprint", fp1),
                                                                                new JProperty("disabled",    true)
                                                                            ).ToString(),
                                                                            Encoding.UTF8,
                                                                            "application/json")))
            {
                Assert.That(offResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            Assert.That(async () => await ConnectSSH(server, "CS002", key1), Throws.Exception,
                        "a disabled SSH key must not let the downloader in");

            // Switch back on -> SFTP sign-in succeeds again.
            using (var onResp = await adminWeb.PostAsync("api/v1/downloadServer/downloaders/sshKeys/switch",
                                                         new StringContent(new JObject(
                                                                               new JProperty("id",          "CS002"),
                                                                               new JProperty("fingerprint", fp1),
                                                                               new JProperty("disabled",    false)
                                                                           ).ToString(),
                                                                           Encoding.UTF8,
                                                                           "application/json")))
            {
                Assert.That(onResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            await using (var connected = await ConnectSSH(server, "CS002", key1))
            await using (var sftp      = await connected.OpenSFTPClient())
            {
                Assert.That((await sftp.ListDirectoryAsync("/")).Select(e => e.Name), Does.Contain("firmware"));
            }

            // Remove over JSON API -> gone.
            using (var remResp = await adminWeb.PostAsync("api/v1/downloadServer/downloaders/sshKeys/remove",
                                                          new StringContent(new JObject(
                                                                                new JProperty("id",          "CS002"),
                                                                                new JProperty("fingerprint", fp1)
                                                                            ).ToString(),
                                                                            Encoding.UTF8,
                                                                            "application/json")))
            {
                Assert.That(remResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            Assert.That(server.ExtAPI.GetSSHKeys(User_Id.Parse("CS002")), Is.Empty);

            // And over the CLI command 'downloaders sshKeys'.
            using var cli     = new DownloadServerCLI(server);
            var command       = new DownloadersCommand(cli);
            var key2          = SshHostKey.GenerateEd25519();
            var line2         = SshPublicKey.FromHostKey(key2, "cli-key").ToAuthorizedKeyLine();
            var fp2           = SshFingerprint.Sha256(key2.PublicKeyBlob);

            var addedSaid     = await command.Execute([ "downloaders", "sshKeys", "CS002", "add", line2 ], CancellationToken.None);
            Assert.That(String.Join("\n", addedSaid), Does.Contain(fp2));

            var listedSaid    = await command.Execute([ "downloaders", "sshKeys", "CS002" ], CancellationToken.None);
            Assert.That(String.Join("\n", listedSaid), Does.Contain(fp2));

            var removedSaid   = await command.Execute([ "downloaders", "sshKeys", "CS002", "remove", fp2 ], CancellationToken.None);
            Assert.That(String.Join("\n", removedSaid), Does.Contain("no more"));
            Assert.That(server.ExtAPI.GetSSHKeys(User_Id.Parse("CS002")), Is.Empty);

        }

        #endregion

        #region Single-PUT streaming beyond 8 MiB and runtime sweep of stale partial uploads

        [Test]
        public async Task ASinglePutStreamsBeyondHermodsBufferedLimit_AndStaleMultipartFilesAreSwept()
        {

            var server        = await Started();

            var adminPassword = "Admin-Test-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10));
            var adminAccount  = server.ExtAPI.Users.First(u => u.Id == WWCPNode.DefaultAdminUser);
            await server.ExtAPI.ChangePassword([ adminAccount ], adminPassword, SuppressNotifications: true);

            using var adminWeb = await SignedInWebClient(server, WWCPNode.DefaultAdminUser.ToString(), adminPassword);

            // Stale unfinished partial upload sitting on disk while running: swept on the next publication.
            var staleFile = Path.Combine(server.DirectoryOf("firmware"), DownloadServerNode.PublishPrefix + "stale123");
            File.WriteAllBytes(staleFile, [ 9, 9, 9 ]);
            File.SetLastWriteTimeUtc(staleFile, DateTime.UtcNow.AddDays(-2));

            // 12 MiB > Hermod's 8 MiB DefaultMaxBufferedHTTPBodySize: succeeds in a single PUT because PutFile streams HTTPBodyStream.
            var largeBytes    = RandomNumberGenerator.GetBytes(12 * 1024 * 1024);
            var expectedHash  = Convert.ToHexStringLower(SHA256.HashData(largeBytes));

            using var putResp = await adminWeb.PutAsync("api/v1/downloadServer/files/firmware/single-12mib.bin",
                                                        new ByteArrayContent(largeBytes));
            var putBody       = await putResp.Content.ReadAsStringAsync();

            Assert.That(putResp.StatusCode, Is.EqualTo(HttpStatusCode.OK), putBody);
            Assert.That(JObject.Parse(putBody)["file"]!["sha256"]!.Value<String>(), Is.EqualTo(expectedHash));
            Assert.That(File.Exists(staleFile), Is.False, "stale unfinished publication was swept during runtime");

        }

        #endregion

    }

}
