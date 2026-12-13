/**
 * What the download server's pages say alike of what is offered and fetched.
 */

/** A number of bytes as somebody reads it: "512 B", "1.4 MiB". */
export function sizeOf(Bytes: number): string {

    if (!Number.isFinite(Bytes) || Bytes < 0)
        return '-';

    if (Bytes < 1024)
        return `${Bytes} B`;

    const units = [ 'KiB', 'MiB', 'GiB', 'TiB' ];

    let value = Bytes / 1024;
    let unit  = 0;

    while (value >= 1024 && unit < units.length - 1) {
        value /= 1024;
        unit++;
    }

    return `${value < 10 ? value.toFixed(1) : Math.round(value)} ${units[unit]}`;

}

/** Where this web interface was reached at: what a charging station would be told to download from, failing a better name. */
export function thisHost(): string {
    return typeof location !== 'undefined' && location.hostname.length > 0 ? location.hostname : 'downloads.example.org';
}

/** Whether a host name is only this machine's loopback. */
function isLoopback(Host: string): boolean {
    const bare = Host.replace(/^\[|\]$/g, '').toLowerCase();
    return bare === '127.0.0.1' || bare === 'localhost' || bare === '::1';
}

/**
 * The host name charging stations reach SFTP at: what "publicURL" says where
 * one is configured, else the HTTP download port's guessed host where the web
 * interface itself was opened on the loopback, and else where the browser
 * reached this page.
 */
export function sftpHostOf(PublicURL?: string | null, GuessedURL?: string | null): string {

    if (PublicURL !== undefined && PublicURL !== null && PublicURL.length > 0) {
        try {
            const host = new URL(PublicURL).hostname;
            if (host.length > 0)
                return host;
        } catch { /* fall through */ }
    }

    const browserHost = thisHost();

    if (isLoopback(browserHost) && GuessedURL !== undefined && GuessedURL !== null && GuessedURL.length > 0) {
        try {
            const guessed = new URL(GuessedURL).hostname;
            if (guessed.length > 0 && !isLoopback(guessed))
                return guessed;
        } catch { /* fall through */ }
    }

    return browserHost;

}
