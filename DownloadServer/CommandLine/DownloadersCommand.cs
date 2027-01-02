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

using org.GraphDefined.Vanaheimr.CLI;
using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.Node.Web;

#endregion

namespace cloud.charging.open.DownloadServer.CommandLine
{

    /// <summary>
    /// The accounts files are downloaded under: listed, made, given a new
    /// password, given SSH keys for SFTP, and taken away.
    /// </summary>
    /// <param name="CLI">The command line of the download server to ask.</param>
    public class DownloadersCommand(DownloadServerCLI CLI) : ACLICommand<DownloadServerCLI>(CLI),
                                                             ICLICommand
    {

        #region Data

        /// <summary>
        /// The name this is typed as.
        /// </summary>
        public static readonly String CommandName = "downloaders";

        private static readonly String[] Add       = [ "add" ];
        private static readonly String[] Password  = [ "password" ];
        private static readonly String[] Remove    = [ "remove", "delete" ];
        private static readonly String[] SSHKeys   = [ "sshKeys", "keys" ];

        #endregion

        #region Suggest(Arguments)

        public override IEnumerable<SuggestionResponse> Suggest(String[] Arguments)
        {

            if (Arguments.Length == 1)
                return CommandName.StartsWith(Arguments[0], StringComparison.OrdinalIgnoreCase)
                           ? [ SuggestionResponse.CommandCompleted(CommandName) ]
                           : [];

            if (Arguments.Length == 2)
                return new[] { "add", "password", "remove", "sshKeys" }.
                           Where (sub => sub.StartsWith(Arguments[1], StringComparison.OrdinalIgnoreCase)).
                           Select(sub => SuggestionResponse.ParameterCompleted($"{CommandName} {sub}"));

            // The downloaders there are, for the one to change.
            if (Arguments.Length == 3 && (Is(Arguments[1], Password) || Is(Arguments[1], Remove) || Is(Arguments[1], SSHKeys)))
                return cli.DownloadServer.DownloaderAccounts.
                           Select(user => user.Id.ToString()).
                           Where (name => name.StartsWith(Arguments[2], StringComparison.OrdinalIgnoreCase)).
                           Select(name => SuggestionResponse.ParameterCompleted($"{CommandName} {Arguments[1]} {name}"));

            if (Arguments.Length == 4 && Is(Arguments[1], SSHKeys))
                return new[] { "add", "remove" }.
                           Where (sub => sub.StartsWith(Arguments[3], StringComparison.OrdinalIgnoreCase)).
                           Select(sub => SuggestionResponse.ParameterCompleted($"{CommandName} {Arguments[1]} {Arguments[2]} {sub}"));

            if (Arguments.Length == 5 && Is(Arguments[1], SSHKeys) && Is(Arguments[3], Remove) &&
                User_Id.TryParse(Arguments[2], out var userId))
                return cli.DownloadServer.ExtAPI.GetSSHKeys(userId).
                           Select(key  => key.Fingerprint).
                           Where (fp   => fp.StartsWith(Arguments[4], StringComparison.OrdinalIgnoreCase)).
                           Select(fp   => SuggestionResponse.ParameterCompleted($"{CommandName} {Arguments[1]} {Arguments[2]} {Arguments[3]} {fp}"));

            return [];

        }

        #endregion

        #region Execute(Arguments, CancellationToken)

        public override async Task<String[]> Execute(String[]           Arguments,
                                                     CancellationToken  CancellationToken)
        {

            if (Arguments.Length == 1)
                return Listed();

            if (Is(Arguments[1], Add))
            {

                if (Arguments.Length < 3)
                    return [ $"{CommandName} add <name> [<what it is called>] - e.g. '{CommandName} add CS001 Charging station in the yard'" ];

                if (!cli.MayDo(Permission.Edit(DownloadServerAccess.Downloaders), CommandName, out var refused))
                    return [ refused ];

                return Said(await cli.DownloadServer.AddDownloader(Arguments[2],
                                                                   Arguments.Length > 3 ? String.Join(' ', Arguments[3..]) : null,
                                                                   cli.Caller.ToString()));

            }

            if (Is(Arguments[1], Password) || Is(Arguments[1], Remove))
            {

                if (Arguments.Length != 3)
                    return [ $"{CommandName} {Arguments[1]} <name>" ];

                if (!cli.MayDo(Permission.Edit(DownloadServerAccess.Downloaders), CommandName, out var refused))
                    return [ refused ];

                return Said(Is(Arguments[1], Password)
                                ? await cli.DownloadServer.NewDownloaderPassword(Arguments[2], cli.Caller.ToString())
                                : await cli.DownloadServer.RemoveDownloader     (Arguments[2], cli.Caller.ToString()));

            }

            if (Is(Arguments[1], SSHKeys))
            {

                if (Arguments.Length < 3)
                    return [ $"{CommandName} sshKeys <name> [add <authorized_keys line> | remove <fingerprint>]" ];

                var downloaderName = Arguments[2];

                if (Arguments.Length == 3)
                    return ListedSSHKeys(downloaderName);

                if (Is(Arguments[3], Add) && Arguments.Length >= 5)
                {

                    if (!cli.MayDo(Permission.Edit(DownloadServerAccess.Downloaders), CommandName, out var refused))
                        return [ refused ];

                    return Said(await cli.DownloadServer.AddDownloaderSSHKey(downloaderName,
                                                                             String.Join(' ', Arguments[4..]),
                                                                             null,
                                                                             cli.Caller.ToString()));

                }

                if (Is(Arguments[3], Remove) && Arguments.Length == 5)
                {

                    if (!cli.MayDo(Permission.Edit(DownloadServerAccess.Downloaders), CommandName, out var refused))
                        return [ refused ];

                    return Said(await cli.DownloadServer.RemoveDownloaderSSHKey(downloaderName,
                                                                                Arguments[4],
                                                                                cli.Caller.ToString()));

                }

                return [ $"{CommandName} sshKeys <name> [add <authorized_keys line> | remove <fingerprint>]" ];

            }

            return [ Help() ];

        }

        #endregion


        #region (private) Listed() / ListedSSHKeys(Id)

        private String[] Listed()
        {

            if (!cli.MayDo(Permission.Read(DownloadServerAccess.Downloaders), CommandName, out var refused))
                return [ refused ];

            var downloaders  = cli.DownloadServer.DownloaderAccounts;

            if (downloaders.Count == 0)
                return [ $"There is no downloader. '{CommandName} add <name>' makes one." ];

            var downloaded   = cli.DownloadServer.Downloads.Downloaders.ToDictionary(one => one.Name, StringComparer.OrdinalIgnoreCase);

            return [
                       $"{downloaders.Count} downloader(s):",
                       .. downloaders.Select(user => {

                              var id       = user.Id.ToString();
                              var keyCount = cli.DownloadServer.ExtAPI.GetSSHKeys(user.Id).Count(key => !key.IsDisabled);
                              var keysText = keyCount > 0 ? $", {keyCount} SSH key(s)" : "";

                              return downloaded.TryGetValue(id, out var made)
                                         ? $"    {id,-24} {user.Name.FirstText(),-32} {made.Downloads} download(s), the last at {made.Last.ToUniversalTime():yyyy-MM-dd HH:mm:ss}Z{keysText}"
                                         : $"    {id,-24} {user.Name.FirstText(),-32} nothing downloaded yet{keysText}";

                          })
                   ];

        }

        private String[] ListedSSHKeys(String Id)
        {

            if (!cli.MayDo(Permission.Read(DownloadServerAccess.Downloaders), CommandName, out var refused))
                return [ refused ];

            var found = cli.DownloadServer.DownloaderAccounts.
                            FirstOrDefault(user => String.Equals(user.Id.ToString(), Id.Trim(), StringComparison.OrdinalIgnoreCase));

            if (found is null)
                return [ $"There is no downloader '{Id}'." ];

            var keys = cli.DownloadServer.ExtAPI.GetSSHKeys(found.Id);

            if (keys.Count == 0)
                return [ $"'{found.Id}' has no SSH key. '{CommandName} sshKeys {found.Id} add <authorized_keys line>' lets one in." ];

            return [
                       $"{keys.Count} SSH key(s) of '{found.Id}':",
                       .. keys.Select(key => {
                              var called = key.Label ?? (key.Key.PublicKey.Comment is { Length: > 0 } comment ? comment : null);
                              return $"    {key.Fingerprint}  {key.Key.PublicKey.Algorithm}  {key.Created.ToUniversalTime():yyyy-MM-dd HH:mm}Z" +
                                     (key.IsDisabled ? "  [off]" : "") +
                                     (called is not null ? $"  {called}" : "");
                          })
                   ];

        }

        #endregion

        #region (private static) Said(Change)

        private static String[] Said(DownloaderChange Change)

            => Change.Password is not null
                   ? [ Change.Said,
                       $"Its password, shown this once: {Change.Password}" ]
                   : [ Change.Said ];

        #endregion

        #region (private static) Is(Text, Words)

        private static Boolean Is(String Text, String[] Words)

            => Words.Any(word => word.Equals(Text, StringComparison.OrdinalIgnoreCase));

        #endregion

        #region Help()

        public override String Help()

            => $"{CommandName} [add <name> [<what it is called>] | password <name> | sshKeys <name> [add <key> | remove <fingerprint>] | remove <name>] - " +
                "the accounts files are downloaded under: listed, made, given a new password or SSH keys, taken away";

        #endregion

    }

}
