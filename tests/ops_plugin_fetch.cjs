// Route only the installed release plugin's official requests to the loopback fixture.
if (process.argv[1]?.includes('ff-workbench-release') && process.argv[1]?.endsWith('server.mjs')) {
  const origin = process.env.FF_OPS_TEST_GITHUB;
  if (!origin || new URL(origin).hostname !== '127.0.0.1') throw new Error('Missing loopback fixture');
  const original = globalThis.fetch;
  globalThis.fetch = (input, options) => {
    const source = new URL(input);
    if (source.protocol !== 'https:' ||
      !['api.github.com', 'uploads.github.com', 'github.com'].includes(source.hostname))
      throw new Error('Fixture refuses real network');
    return original(new URL('/' + source.hostname + source.pathname + source.search, origin), options);
  };
}
