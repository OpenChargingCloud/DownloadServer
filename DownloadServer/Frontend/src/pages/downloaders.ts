import { api, type Downloader, type DownloaderSSHKey, type DownloadersChanged } from '../api/client';
import { auth } from '../auth';
import type { Page } from '@node/router';
import { mayButNot, reloadButton, shell } from '@node/shell';
import { copyText, errorMessage, field, formatSince, formatTimestamp, whileSaving } from '@node/ui';
import { anyFormTypedSinceDrawn, unsaved } from '@node/unsaved';
import { html, nothing, render, repeat, type TemplateResult } from '@node/view';

/**
 * The accounts files are downloaded under: accounts of the node in the
 * downloader role, one a charging station as a rule - made here with a
 * password made up for them and shown once, given a new one, given SSH public
 * keys for SFTP without a password, and taken away.
 *
 * A downloader taken away keeps its account and the record of what it
 * downloaded; it may only download no more.
 */
export const downloadersPage: Page = {

    title: 'Downloaders',

    render({ root }) {

        const content = shell(root, {
            active:    '/downloadServer/downloaders',
            title:     'Downloaders',
            subtitle:  'the accounts charging stations download under.',
            actions:   reloadButton(() => load())
        });

        render(content, html`<div class="loading">Loading ...</div>`);

        const mayChange = auth.can('downloaders', 'edit');

        let cancelled = false;
        let current: Downloader[] | null = null;
        let opened    = new Set<string>();

        /** The password just made, shown until the page is drawn anew from the node. */
        let shown: { downloader: string; password: string } | null = null;


        function draw(): void {

            if (current === null)
                return;

            render(content, html`

                ${mayChange ? nothing : html`
                    <div class="notice">
                        ${mayButNot('look at the downloaders', 'make or change them')}
                    </div>
                `}

                <div class="cards stacked">
                    ${shown !== null ? passwordCard(shown.downloader, shown.password) : nothing}
                    ${downloadersCard(current)}
                    ${addCard()}
                </div>

            `);

        }


        /** The password just made: shown this once, and never again. */
        function passwordCard(Downloader: string, Password: string): TemplateResult {

            return html`
                <section class="card" id="password-card">

                    <h2><i class="fa-solid fa-key"></i> The password of ${Downloader}</h2>

                    <p class="hint">
                        Shown this once: the download server keeps only what checks it. Give it to the charging station now -
                        as the credentials of the download URL, or of SFTP.
                    </p>

                    <div class="password-shown">
                        <code id="password">${Password}</code>
                        <button type="button" class="btn small" id="copy-password"
                                @click=${(event: Event) => void copied(event, Password)}>Copy</button>
                        <button type="button" class="btn small" id="hide-password"
                                @click=${() => { shown = null; draw(); }}>Done</button>
                    </div>

                </section>
            `;

        }


        async function copied(Event: Event, Password: string): Promise<void> {
            const button = Event.currentTarget as HTMLButtonElement;
            button.textContent = await copyText(Password);
        }


        function downloadersCard(Downloaders: Downloader[]): TemplateResult {

            return html`
                <section class="card" id="downloaders">

                    <h2><i class="fa-solid fa-charging-station"></i> Downloaders <span class="chip">${Downloaders.length}</span></h2>

                    ${Downloaders.length === 0
                          ? html`<p class="hint" id="no-downloaders">None yet: nobody may download. Make one below - one a charging station or a local controller, named as it is.</p>`
                          : html`
                              <div class="table-scroll">
                                  <table class="records downloaders">
                                      <thead>
                                          <tr>
                                              <th>Name</th>
                                              <th>Called</th>
                                              <th class="right">SSH keys</th>
                                              <th class="right">Downloads</th>
                                              <th>Last download</th>
                                              <th></th>
                                          </tr>
                                      </thead>
                                      <tbody>
                                          ${repeat(Downloaders, downloader => downloader.id, downloader => downloaderRows(downloader))}
                                      </tbody>
                                  </table>
                              </div>
                          `}

                    <div class="form-actions">
                        <span id="downloaders-note"  class="form-notice" role="status"></span>
                        <span id="downloaders-error" class="form-error"  role="alert"></span>
                    </div>

                </section>
            `;

        }


        function downloaderRows(Downloader: Downloader): TemplateResult {

            const open        = opened.has(Downloader.id);
            const keys        = Downloader.sshKeys ?? [];
            const activeKeys  = keys.filter(key => !key.isDisabled).length;
            const disabledKeys = keys.length - activeKeys;

            return html`
                <tr data-downloader="${Downloader.id}" class="downloader ${open ? 'opened' : ''}" @click=${(event: Event) => toggleRow(event, Downloader.id)}>
                    <td><code>${Downloader.id}</code> ${Downloader.disabled ? html`<span class="chip bad">disabled</span>` : nothing}</td>
                    <td>${Downloader.name !== Downloader.id ? Downloader.name : ''}</td>
                    <td class="right">
                        ${keys.length === 0
                              ? '0'
                              : disabledKeys > 0
                                    ? html`${activeKeys} <span class="muted">(${disabledKeys} off)</span>`
                                    : String(activeKeys)}
                    </td>
                    <td class="right" @click=${(event: Event) => event.stopPropagation()}>
                        ${Downloader.downloads > 0
                              ? html`<a href="downloadServer/downloads?downloader=${encodeURIComponent(Downloader.id)}">${Downloader.downloads}</a>`
                              : '0'}
                    </td>
                    <td>${Downloader.lastDownload !== null
                              ? html`${formatTimestamp(Downloader.lastDownload)} <span class="muted">${formatSince(Downloader.lastDownload)}</span>`
                              : html`<span class="muted">never</span>`}</td>
                    <td class="record-actions" @click=${(event: Event) => event.stopPropagation()}>
                        <button type="button" class="btn small" data-keys="${Downloader.id}"
                                @click=${() => toggleId(Downloader.id)}>${open ? 'Hide keys' : 'SSH keys'}</button>
                        <button type="button" class="btn small" data-password="${Downloader.id}" ?disabled=${!mayChange}
                                @click=${() => void newPassword(Downloader)}>New password</button>
                        <button type="button" class="btn small danger" data-remove="${Downloader.id}" ?disabled=${!mayChange}
                                @click=${() => void remove(Downloader)}>Remove</button>
                    </td>
                </tr>
                ${open ? downloaderKeysRow(Downloader, keys) : nothing}
            `;

        }


        function downloaderKeysRow(Downloader: Downloader, Keys: DownloaderSSHKey[]): TemplateResult {

            return html`
                <tr class="downloader-details" data-details="${Downloader.id}">
                    <td colspan="6">
                        <div class="downloader-keys-panel">

                            <h3><i class="fa-solid fa-key"></i> SSH keys of <code>${Downloader.id}</code></h3>

                            ${Keys.length === 0
                                  ? html`<p class="hint">No SSH key yet: over SFTP <code>${Downloader.id}</code> signs in only where passwords open SSH.</p>`
                                  : html`
                                      <div class="table-scroll">
                                          <table class="records">
                                              <thead>
                                                  <tr><th>Key</th><th>Called</th><th>Added</th><th>State</th><th></th></tr>
                                              </thead>
                                              <tbody>
                                                  ${repeat(Keys, key => key.fingerprint, key => html`
                                                      <tr data-ssh-key="${key.fingerprint}">
                                                          <td>
                                                              ${key.algorithm}<br />
                                                              <code class="muted">${key.fingerprint}</code>
                                                          </td>
                                                          <td>
                                                              ${key.label ?? (key.comment.length > 0 ? key.comment : html`<span class="muted">-</span>`)}
                                                              ${key.label !== null && key.comment.length > 0 ? html`<br /><span class="muted">${key.comment}</span>` : nothing}
                                                          </td>
                                                          <td>
                                                              ${formatTimestamp(key.created)}
                                                              ${key.createdBy !== null ? html`<br /><span class="muted">by ${key.createdBy}</span>` : nothing}
                                                          </td>
                                                          <td>${key.isDisabled ? html`<span class="chip">off</span>` : html`<span class="chip ok">on</span>`}</td>
                                                          <td class="record-actions">
                                                              <button type="button" class="btn small" data-switch-key="${key.fingerprint}" ?disabled=${!mayChange}
                                                                      @click=${() => void switchSSHKey(Downloader, key)}>${key.isDisabled ? 'Switch on' : 'Switch off'}</button>
                                                              <button type="button" class="btn small danger" data-remove-key="${key.fingerprint}" ?disabled=${!mayChange}
                                                                      @click=${() => void removeSSHKey(Downloader, key)}>Remove</button>
                                                          </td>
                                                      </tr>
                                                  `)}
                                              </tbody>
                                          </table>
                                      </div>
                                  `}

                            <form id="add-ssh-key-${Downloader.id}" class="form-stack downloader-key-form"
                                  @submit=${(event: SubmitEvent) => onAddSSHKey(event, Downloader.id)}>

                                <label>New SSH public key
                                    <textarea name="key" rows="2" required autocomplete="off" spellcheck="false"
                                              placeholder="ssh-ed25519 AAAA... ${Downloader.id}" ?disabled=${!mayChange}></textarea>
                                    <span class="hint">
                                        The public key (.pub line, authorized_keys line with options, or PuTTYgen public key block) for SFTP without a password - never the private key.
                                    </span>
                                </label>

                                <label>Key label
                                    <input type="text" name="label" autocomplete="off"
                                           placeholder="Optional label, e.g. Modem key 2026" ?disabled=${!mayChange} />
                                </label>

                                <div class="form-actions">
                                    <button type="submit" class="btn primary small" ?disabled=${!mayChange}>Add SSH key</button>
                                    <span id="add-ssh-key-${Downloader.id}-note"  class="form-notice" role="status"></span>
                                    <span id="add-ssh-key-${Downloader.id}-error" class="form-error"  role="alert"></span>
                                </div>

                            </form>

                        </div>
                    </td>
                </tr>
            `;

        }


        /** The form of a new downloader: the name it signs in with, what it is called, and an optional SSH public key. */
        function addCard(): TemplateResult {

            return html`
                <section class="card" id="add-downloader-card">

                    <h2><i class="fa-solid fa-plus"></i> A new downloader</h2>

                    <form id="add-downloader" class="form-stack" @submit=${onAdd}>

                        <label>Name
                            <input type="text" name="id" required autocomplete="off" spellcheck="false"
                                   pattern="[A-Za-z0-9._\\-]+" maxlength="64"
                                   placeholder="CS001" ?disabled=${!mayChange} />
                            <span class="hint">
                                What it signs in with - as a rule the name of the charging station or the local controller,
                                so that the downloads say which of them fetched what. Letters, digits, '.', '-' and '_'.
                            </span>
                        </label>

                        <label>Called
                            <input type="text" name="name" autocomplete="off"
                                   placeholder="Charging station in the yard" ?disabled=${!mayChange} />
                            <span class="hint">What it is, for whoever reads the list; its name where empty.</span>
                        </label>

                        <label>SSH public key
                            <textarea name="sshKey" rows="2" autocomplete="off" spellcheck="false"
                                      placeholder="ssh-ed25519 AAAA... CS001 (optional)" ?disabled=${!mayChange}></textarea>
                            <span class="hint">
                                Optional: let in at once for SFTP without a password. More keys can be added or switched off under "SSH keys" later.
                            </span>
                        </label>

                        <label>SSH key label
                            <input type="text" name="sshKeyLabel" autocomplete="off"
                                   placeholder="Optional label for the SSH key" ?disabled=${!mayChange} />
                        </label>

                        <div class="form-actions">
                            <button type="submit" class="btn primary" ?disabled=${!mayChange}>Make the downloader</button>
                            <span id="add-downloader-note"  class="form-notice" role="status"></span>
                            <span id="add-downloader-error" class="form-error"  role="alert"></span>
                        </div>

                    </form>

                </section>
            `;

        }


        function toggleRow(Event: Event, Id: string): void {

            if ((window.getSelection()?.toString() ?? '').length > 0 || (Event.target as HTMLElement).closest('a, button, input, textarea, label, form') !== null)
                return;

            toggleId(Id);

        }


        function toggleId(Id: string): void {

            if (opened.has(Id))
                opened.delete(Id);
            else
                opened.add(Id);

            draw();

        }


        function onAdd(event: SubmitEvent): void {

            event.preventDefault();

            const form        = event.currentTarget as HTMLFormElement;
            const id          = field(form, 'id');
            const name        = field(form, 'name');
            const sshKey      = field(form, 'sshKey');
            const sshKeyLabel = field(form, 'sshKeyLabel');

            void change(() => api.downloadServer.addDownloader(id, name, sshKey, sshKeyLabel), '#add-downloader', form);

        }


        function onAddSSHKey(event: SubmitEvent, Id: string): void {

            event.preventDefault();

            const form  = event.currentTarget as HTMLFormElement;
            const key   = field(form, 'key');
            const label = field(form, 'label');

            void change(() => api.downloadServer.addSSHKey(Id, key, label), `#add-ssh-key-${CSS.escape(Id)}`, form, `#add-ssh-key-${Id}`);

        }


        function switchSSHKey(Downloader: Downloader, Key: DownloaderSSHKey): Promise<void> {

            return change(() => api.downloadServer.switchSSHKey(Downloader.id, Key.fingerprint, !Key.isDisabled), '#downloaders');

        }


        function removeSSHKey(Downloader: Downloader, Key: DownloaderSSHKey): Promise<void> {

            if (!confirm(`Take the SSH key ${Key.label ?? Key.fingerprint} away from ${Downloader.id}? It opens SFTP no more.`))
                return Promise.resolve();

            return change(() => api.downloadServer.removeSSHKey(Downloader.id, Key.fingerprint), '#downloaders');

        }


        function newPassword(Downloader: Downloader): Promise<void> {

            if (!confirm(`Give ${Downloader.id} a new password? The one it has opens nothing from then on - the charging station has to be told the new one.`))
                return Promise.resolve();

            return change(() => api.downloadServer.newPassword(Downloader.id), '#downloaders');

        }


        function remove(Downloader: Downloader): Promise<void> {

            if (!confirm(`Take ${Downloader.id} away? It may download no more. The record of what it downloaded is kept.`))
                return Promise.resolve();

            opened.delete(Downloader.id);

            return change(() => api.downloadServer.removeDownloader(Downloader.id), '#downloaders');

        }


        /**
         * Send a change, and draw the downloaders the node has then: what it
         * made of it, not what was sent - with the password it made, once.
         */
        async function change(Send:     () => Promise<DownloadersChanged>,
                              Selector: string,
                              Form:     HTMLFormElement | null = null,
                              RawId?:   string): Promise<void> {

            const find   = (Suffix: string) => RawId !== undefined
                                                   ? document.getElementById(`${RawId.slice(1)}${Suffix}`)
                                                   : content.querySelector<HTMLElement>(`${Selector}${Suffix}`);

            const note   = find('-note');
            const error  = find('-error');

            for (const line of content.querySelectorAll<HTMLElement>('.form-notice, .form-error'))
                line.textContent = '';

            try
            {

                const changed = await whileSaving(content, note, Send);

                current  = changed.downloaders;
                shown    = changed.password !== null && changed.downloader !== null
                               ? { downloader: changed.downloader, password: changed.password }
                               : null;

                draw();
                Form?.reset();

                const said = find('-note');

                if (said !== null)
                    said.textContent = changed.said;

            }
            catch (problem)
            {
                const shownError = find('-error') ?? error;
                if (shownError !== null)
                    shownError.textContent = errorMessage(problem);
            }

        }


        async function load(): Promise<void> {

            try
            {

                const loaded = await api.downloadServer.downloaders();

                if (cancelled)
                    return;

                current  = loaded;
                shown    = null;

                // Loaded anew - Reload - is what the node has, every form too.
                draw();

                for (const form of content.querySelectorAll<HTMLFormElement>('form'))
                    form.reset();

            }
            catch (problem)
            {
                if (!cancelled)
                    render(content, html`
                        <div class="error-box">The downloaders could not be loaded: ${errorMessage(problem)}</div>
                    `);
            }

        }

        const release = unsaved.heldBy(() => anyFormTypedSinceDrawn(content));

        void load();

        return () => { cancelled = true; release(); };

    }

};
