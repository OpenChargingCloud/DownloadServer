import { strict as assert } from 'node:assert';
import { describe, it }     from 'node:test';

import { sftpHostOf }       from './format.ts';


describe('sftpHostOf', () => {

    it('uses the host of publicURL even when the web interface was opened on 127.0.0.1', () => {

        (globalThis as unknown as { location: { hostname: string } }).location = { hostname: '127.0.0.1' };

        assert.equal(sftpHostOf('https://firmware.example.org:8365/charging/', 'http://bench-box:8365/'), 'firmware.example.org');

    });

    it('falls back to the download port\'s guessed host when opened on the loopback without publicURL', () => {

        (globalThis as unknown as { location: { hostname: string } }).location = { hostname: '127.0.0.1' };

        assert.equal(sftpHostOf(null, 'http://bench-box:8365/'), 'bench-box');

    });

    it('uses the host the browser reached when it is not the loopback and no publicURL is set', () => {

        (globalThis as unknown as { location: { hostname: string } }).location = { hostname: 'downloads.yard.local' };

        assert.equal(sftpHostOf(null, 'http://bench-box:8365/'), 'downloads.yard.local');

    });

});
