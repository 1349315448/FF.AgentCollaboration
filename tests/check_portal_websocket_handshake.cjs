const assert = require("node:assert/strict");
const { spawn } = require("node:child_process");
const { createHash, randomBytes, randomUUID } = require("node:crypto");
const { createSocket } = require("node:dgram");
const { once } = require("node:events");
const { connect } = require("node:http2");
const { join, resolve } = require("node:path");
const { createInterface } = require("node:readline");

const [signalingDll,scratchDirectory] = process.argv.slice(2);
const publicOrigin = "https://signal.example.test:64443";

async function freeUdpPort() {
  const socket = createSocket("udp4");
  socket.bind(0,"127.0.0.1");
  await once(socket,"listening");
  const {port} = socket.address();
  await new Promise(done=>socket.close(done));
  return port;
}

async function verifyStun(port) {
  const socket = createSocket("udp4");
  try {
    const transaction = randomBytes(12);
    const request = Buffer.concat([Buffer.from("000100002112a442","hex"),transaction]);
    const response = once(socket,"message",{signal:AbortSignal.timeout(3000)});
    socket.send(request,port,"127.0.0.1");
    const [message] = await response;
    assert.equal(message.readUInt16BE(0),0x0101);
    assert.deepEqual(message.subarray(8,20),transaction);
  } finally { socket.close(); }
}

async function addressOf(child) {
  const lines = createInterface({input:child.stdout});
  const startup = [];
  try {
    for await (const line of lines) {
      if (line.startsWith("FF_SIGNALING ")) return line.slice("FF_SIGNALING ".length);
      startup.push(line);
    }
    throw new Error(`Isolated signaling server exited before starting\n${startup.join("\n")}`);
  } finally { lines.close(); }
}

async function handshake(session,path,headers,expected) {
  const stream = session.request({
    ":method":"CONNECT", ":protocol":"websocket", ":path":path, "sec-websocket-version":"13", ...headers
  },{endStream:false});
  stream.resume();
  const [response] = await once(stream,"response",{signal:AbortSignal.timeout(5000)});
  assert.equal(response[":status"],expected,path);
  if (expected !== 200) stream.close();
  return response;
}

async function verify(session,issuer,stunPort) {
  const [settings] = await once(session,"remoteSettings",{signal:AbortSignal.timeout(5000)});
  assert.equal(settings.enableConnectProtocol,true);

  const id = randomUUID();
  const token = randomBytes(32).toString("hex");
  const paths = `/api/portal/${id}`;
  const guestHash = createHash("sha256").update(token).digest("hex");
  await handshake(session,`${paths}/host`,{"x-ff-guest-hash":guestHash},403);
  const host = await handshake(session,`${paths}/host`,{"x-lx-service-key":issuer,"x-ff-guest-hash":guestHash},200);
  assert.equal(host["x-ff-stun-port"],String(stunPort));
  const guest = {origin:publicOrigin,"sec-websocket-protocol":`ff-portal-v1, ${token}`};
  await handshake(session,`${paths}/guest`,{...guest,origin:"https://invalid.example"},403);
  await handshake(session,`${paths}/guest`,{...guest,"sec-websocket-protocol":`ff-portal-v1, ${"0".repeat(64)}`},403);
  const accepted = await handshake(session,`${paths}/guest`,guest,200);
  assert.equal(accepted["sec-websocket-protocol"],"ff-portal-v1");

  for (const endpoint of ["connect","relay"]) {
    const path = `/api/signaling/v1/rooms/${id}/${endpoint}`;
    await handshake(session,path,{origin:publicOrigin},400);
    await handshake(session,path,{},401);
  }
  console.log("PASS RFC 8441 HTTP/2 Portal host and guest accept valid credentials, reject invalid origins and tokens, and reach federation guards");
}

(async()=>{
  const issuer = randomBytes(32).toString("hex");
  const stunPort = await freeUdpPort();
  const cwd = resolve(scratchDirectory);
  const env = {...process.env,InternalService__Key:issuer,Signaling__PublicOrigin:publicOrigin,Signaling__CertificatePath:"",
    Signaling__StunPort:String(stunPort),
    Signaling__PairingsPath:join(cwd,"pairings.json"),Signaling__FileRelayPath:join(cwd,"file-relay"),
    Logging__EventLog__LogLevel__Default:"None"};
  delete env.FF_UPDATE_ROOT;
  delete env.FF_UPDATE_BOOT;
  const child = spawn("dotnet",[resolve(signalingDll),"--Kestrel:Endpoints:Handshake:Url","http://127.0.0.1:0",
    "--Kestrel:Endpoints:Handshake:Protocols","Http2"],{cwd,stdio:["ignore","pipe","inherit"],windowsHide:true,env});
  const closed = once(child,"close");
  const startup = setTimeout(()=>child.kill(),15000);
  let session;
  try {
    const address = await addressOf(child);
    clearTimeout(startup);
    child.stdout.resume();
    await verifyStun(stunPort);
    session = connect(address);
    await verify(session,issuer,stunPort);
  } finally {
    clearTimeout(startup);
    session?.destroy();
    child.kill();
    await closed;
  }
})().catch(error=>{console.error(error);process.exitCode=1;});
