export function stagingOrigin(raw, allowlist) {
    const match = /^https:\/\/([a-z0-9](?:[a-z0-9.-]*[a-z0-9])?)(?::([0-9]{1,5}))?\/?$/i.exec(raw || '');
    const host = match && match[1].toLowerCase();
    const allowed = (allowlist || '').toLowerCase().split(',').map(value => value.trim());
    const blocked = ['itexam.online', 'www.itexam.online', 'apps.itexam.online', 'www.apps.itexam.online'];
    if (!host || !host.includes('.') || !/[a-z]/.test(host.split('.').pop()) ||
        host.includes('..') || blocked.includes(host) || !allowed.includes(host) ||
        (match[2] && (+match[2] < 1 || +match[2] > 65535))) {
        throw new Error('Refusing target: use an HTTPS staging DNS hostname in STAGING_HOSTS; no production or IP targets.');
    }
    return 'https://' + host + (match[2] ? ':' + match[2] : '');
}
