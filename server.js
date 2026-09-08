#!/usr/bin/env node
"use strict";
/* PDFプレゼンター用 ローカル中継サーバー（外部依存なし・LAN内専用）
   ・pdf-present.html / remote.html を静的配信
   ・同じWiFi内の端末同士をWebSocketで中継（届いたメッセージを他の全クライアントへブロードキャストするだけ） */

const http = require("http");
const fs = require("fs");
const path = require("path");
const crypto = require("crypto");
const os = require("os");
const readline = require("readline");
const { execSync } = require("child_process");

/* ダブルクリック起動時にエラーで即座にウィンドウが閉じてしまうのを防ぐ */
function pauseThenExit(code) {
  const rl = readline.createInterface({ input: process.stdin, output: process.stdout });
  rl.question("\nEnterキーを押すとウィンドウを閉じます...", () => { rl.close(); process.exit(code); });
}
process.on("uncaughtException", err => {
  console.error("\n=== エラーが発生しました ===");
  console.error(err && err.stack ? err.stack : err);
  pauseThenExit(1);
});
process.on("unhandledRejection", err => {
  console.error("\n=== エラーが発生しました ===");
  console.error(err);
  pauseThenExit(1);
});

const PORT = Number(process.env.PORT) || 8787;
const ROOT = __dirname;
const MIME = {
  ".html": "text/html; charset=utf-8", ".js": "text/javascript; charset=utf-8", ".css": "text/css",
  ".png": "image/png", ".jpg": "image/jpeg", ".jpeg": "image/jpeg", ".gif": "image/gif",
  ".svg": "image/svg+xml", ".webp": "image/webp", ".ico": "image/x-icon", ".pdf": "application/pdf",
  ".json": "application/json", ".txt": "text/plain; charset=utf-8",
  ".mp4": "video/mp4", ".webm": "video/webm", ".mp3": "audio/mpeg", ".wav": "audio/wav",
  ".woff": "font/woff", ".woff2": "font/woff2",
};

/* ---------- ブラウザモード用のローカルファイル配信 ----------
   file:// のURLはhttp配信のページ（iframe）へ埋め込めないため、プレゼン画面が
   登録したローカルHTMLをここが代わりに配る。画像やCSSの相対参照が生きるよう、
   登録ファイルと同じフォルダー内だけを /localshare/<id>/<相対パス> で配信する。
   ・登録（POST /localshare）はこのPC自身（ループバック）からしか受け付けない。
     LAN内の他端末からディスクを読ませないための制限。
   ・配信（GET）は登録済みフォルダーの中だけ。外へ出るパスは拒否する。 */
const localShares = new Map();   // id -> { dir, name }
const localShareIds = new Map(); // フルパス -> id（同じファイルの重複登録を防ぐ）
const isLoopback = req => {
  const a = req.socket.remoteAddress || "";
  return a === "127.0.0.1" || a === "::1" || a === "::ffff:127.0.0.1";
};

function handleLocalShareRegister(req, res) {
  if (!isLoopback(req)) { res.writeHead(403); return res.end("プレゼン画面を http://localhost で開いた時だけ登録できます"); }
  let body = "";
  req.on("data", c => { body += c; if (body.length > 10000) req.destroy(); });
  req.on("end", () => {
    try {
      const raw = String(JSON.parse(body).path || "");
      const full = path.resolve(raw);
      const st = fs.statSync(full);
      if (!st.isFile()) throw new Error("ファイルではありません");
      let id = localShareIds.get(full);
      if (!id) {
        id = crypto.randomBytes(8).toString("hex");
        localShareIds.set(full, id);
        localShares.set(id, { dir: path.dirname(full), name: path.basename(full) });
      }
      res.writeHead(200, { "Content-Type": "application/json; charset=utf-8" });
      res.end(JSON.stringify({ url: `/localshare/${id}/${encodeURIComponent(localShares.get(id).name)}` }));
    } catch (err) {
      res.writeHead(400, { "Content-Type": "text/plain; charset=utf-8" });
      res.end("ファイルを開けません: " + (err && err.message || err));
    }
  });
}

function handleLocalShareGet(p, res) {
  const m = p.match(/^\/localshare\/([0-9a-f]+)\/(.+)$/);
  const rec = m && localShares.get(m[1]);
  if (!rec) { res.writeHead(404); return res.end("Not Found"); }
  const base = path.normalize(rec.dir + path.sep);
  const target = path.normalize(path.join(rec.dir, m[2]));
  if (!target.toLowerCase().startsWith(base.toLowerCase())) { res.writeHead(403); return res.end("Forbidden"); }
  fs.readFile(target, (err, data) => {
    if (err) { res.writeHead(404); return res.end("Not Found"); }
    res.writeHead(200, {
      "Content-Type": MIME[path.extname(target).toLowerCase()] || "application/octet-stream",
      "Cache-Control": "no-store, must-revalidate",
    });
    res.end(data);
  });
}

const server = http.createServer((req, res) => {
  let p = decodeURIComponent((req.url || "/").split("?")[0]);
  if (req.method === "POST" && p === "/localshare") return handleLocalShareRegister(req, res);
  if (p.startsWith("/localshare/")) return handleLocalShareGet(p, res);
  if (p === "/") p = "/remote.html";
  const file = path.normalize(path.join(ROOT, p));
  if (!file.startsWith(ROOT)) { res.writeHead(403); return res.end("Forbidden"); }
  fs.readFile(file, (err, data) => {
    if (err) { res.writeHead(404); return res.end("Not Found"); }
    /* HTMLをキャッシュさせると、更新したのに古い画面のまま動いていて原因究明に時間を取られる。
       LAN内の数KB〜数百KBなので毎回取り直して構わない。 */
    res.writeHead(200, {
      "Content-Type": MIME[path.extname(file)] || "application/octet-stream",
      "Cache-Control": "no-store, must-revalidate",
    });
    res.end(data);
  });
});

/* ---------- 極小 WebSocket 実装（依存ライブラリなし。単一フレーム/非圧縮のみ対応） ---------- */
const WS_MAGIC = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
const clients = new Map();             // socket -> "studio" | "remote" | "display" | "unknown"

function tryParseFrame(buf) {
  if (buf.length < 2) return null;
  const b0 = buf[0], b1 = buf[1];
  const fin = !!(b0 & 0x80);
  const opcode = b0 & 0x0f;
  const masked = !!(b1 & 0x80);
  let len = b1 & 0x7f, offset = 2;
  if (len === 126) { if (buf.length < 4) return null; len = buf.readUInt16BE(2); offset = 4; }
  else if (len === 127) { if (buf.length < 10) return null; len = Number(buf.readBigUInt64BE(2)); offset = 10; }
  let mask = null;
  if (masked) { if (buf.length < offset + 4) return null; mask = buf.slice(offset, offset + 4); offset += 4; }
  if (buf.length < offset + len) return null;
  let payload = buf.slice(offset, offset + len);
  if (masked) { payload = Buffer.from(payload); for (let i = 0; i < payload.length; i++) payload[i] ^= mask[i % 4]; }
  return { fin, opcode, payload, frameLength: offset + len };
}

function encodeFrame(str) {
  const data = Buffer.from(str, "utf8");
  const len = data.length;
  let header;
  if (len < 126) header = Buffer.from([0x81, len]);
  else if (len < 65536) { header = Buffer.alloc(4); header[0] = 0x81; header[1] = 126; header.writeUInt16BE(len, 2); }
  else { header = Buffer.alloc(10); header[0] = 0x81; header[1] = 127; header.writeBigUInt64BE(BigInt(len), 2); }
  return Buffer.concat([header, data]);
}

const DISPLAY_MESSAGES = new Set(["state", "bg", "img", "live", "replayLive", "point", "hover", "hoverEnd", "cursor", "editPreview", "deck", "pdfSource", "timer", "webOp", "capFrame"]);
/* 資料そのもの（pdfSource）とページ割当（deck）は顧客画面だけが要る。iPadへ数MB流すと
   ペンの反応が落ちるので中継しない。全文JSON.parseは背景画像で重くなるため、
   自前の送信は必ず t を先頭に置く決まりを利用して先頭だけを見る。
   capFrame（画面共有のJPEGフレーム）も同じ理由でiPadへは流さない。 */
const DISPLAY_ONLY = ['{"t":"deck"', '{"t":"pdfSource"', '{"t":"webOp"', '{"t":"capFrame"', '{"t":"editPreview"'];
function messageForRole(str, role) {
  if (role !== "display") return DISPLAY_ONLY.some(head => str.startsWith(head)) ? null : str;
  let msg;
  try { msg = JSON.parse(str); } catch (_) { return null; }
  if (!DISPLAY_MESSAGES.has(msg.t)) return null;
  if (msg.t === "img" && msg.audience !== "public") return null;
  /* 入力中の文字の仮表示。送信側でも止めているが、シャドウの文字はここでも通さない */
  if (msg.t === "editPreview" && msg.object?.shadow) return null;
  if (msg.t === "state") {
    delete msg.drafts; delete msg.memos;       // 顧客画面へ非公開レイヤー自体を渡さない
    msg.objs = (msg.objs || []).filter(o => !o.shadow); // 送信側の不具合時もシャドウを遮断
  }
  return JSON.stringify(msg);
}

/* 受講者画面が何台繋がっているかをプレゼン画面へ知らせる。ページ側の自己申告と違い、
   タブを閉じた・クラッシュした・古い版のまま、のどれでもソケットの接続断で確実に検知できる。 */
function broadcastDisplayPresence() {
  let count = 0;
  for (const role of clients.values()) if (role === "display") count++;
  broadcast(JSON.stringify({ t: "displayPresence", count }));
}

function broadcast(str, exceptSocket) {
  const frames = new Map();
  for (const [s, role] of clients) {
    if (s === exceptSocket || s.destroyed) continue;
    const outgoing = messageForRole(str, role);
    if (outgoing == null) continue;
    let frame = frames.get(outgoing);
    if (!frame) { frame = encodeFrame(outgoing); frames.set(outgoing, frame); }
    s.write(frame);
  }
}

server.on("upgrade", (req, socket) => {
  if ((req.headers["upgrade"] || "").toLowerCase() !== "websocket") return socket.destroy();
  const key = req.headers["sec-websocket-key"];
  const accept = crypto.createHash("sha1").update(key + WS_MAGIC).digest("base64");
  socket.write(
    "HTTP/1.1 101 Switching Protocols\r\n" +
    "Upgrade: websocket\r\n" +
    "Connection: Upgrade\r\n" +
    `Sec-WebSocket-Accept: ${accept}\r\n\r\n`
  );
  clients.set(socket, "unknown");
  let buf = Buffer.alloc(0);
  /* ブラウザは大きいメッセージ（PDFページの背景画像など）を128KB程度で分割して送ってくる。
     継続フレーム(opcode 0)を繋ぎ直してから中継しないと、受信側でJSONが途中で切れて壊れる。 */
  let fragOpcode = 0, fragParts = [];
  socket.on("data", chunk => {
    buf = Buffer.concat([buf, chunk]);
    while (true) {
      const parsed = tryParseFrame(buf);
      if (!parsed) break;
      buf = buf.slice(parsed.frameLength);

      if (parsed.opcode === 0x8) { socket.end(); return; }
      if (parsed.opcode === 0x9 || parsed.opcode === 0xa) continue;  // ping/pongは中継しない

      if (parsed.opcode === 0x0) {
        if (!fragParts.length) continue;                 // 開始フレームを取り逃していたら捨てる
        fragParts.push(parsed.payload);
      } else {
        fragOpcode = parsed.opcode;
        fragParts = [parsed.payload];
      }
      if (!parsed.fin) continue;                         // 続きが来るのでまだ中継しない

      const full = fragParts.length === 1 ? fragParts[0] : Buffer.concat(fragParts);
      fragParts = [];
      if (fragOpcode === 0x1) {
        const text = full.toString("utf8");
        try {
          const msg = JSON.parse(text);
          if (msg.t === "hello" && ["studio", "remote", "display"].includes(msg.role)) {
            clients.set(socket, msg.role);
            broadcastDisplayPresence();   // 誰が繋がっても現在のdisplay数を配る（後から開いたプレゼン画面にも届く）
            continue;
          }
        } catch (_) {}
        broadcast(text, socket);
      }
    }
  });
  socket.on("close", () => {
    const role = clients.get(socket);
    clients.delete(socket);
    if (role === "display") broadcastDisplayPresence();
  });
  socket.on("error", () => clients.delete(socket));
});

function localIPs() {
  const ifaces = os.networkInterfaces();
  const out = [];
  for (const name of Object.keys(ifaces)) for (const i of ifaces[name])
    if (i.family === "IPv4" && !i.internal) out.push(i.address);
  return out;
}

/* ポートを掴んでいるのが「前回起動したままの自分自身（server.exe/node）」なら、
   ユーザーに手動でタスクマネージャーを開かせずに済むよう自動で終了させて起動し直す。
   無関係な別アプリがポートを使っている場合は、誤って落とさないよう従来通りエラー表示する。 */
function findPidOnPort(port) {
  try {
    const out = execSync(`netstat -ano -p tcp`, { encoding: "utf8", windowsHide: true });
    for (const line of out.split("\n")) {
      const m = line.match(/^\s*TCP\s+\S*:(\d+)\s+\S+\s+LISTENING\s+(\d+)\s*$/i);
      if (m && Number(m[1]) === port) return Number(m[2]);
    }
  } catch (_) { /* netstatが使えない環境では諦めて従来のエラー表示に落ちる */ }
  return null;
}
function processNameOf(pid) {
  try {
    const out = execSync(`tasklist /FI "PID eq ${pid}" /FO CSV /NH`, { encoding: "utf8", windowsHide: true });
    const m = out.match(/^"([^"]+)"/);
    return m ? m[1] : null;
  } catch (_) { return null; }
}

let killedStalePid = false;
server.on("error", err => {
  if (err.code === "EADDRINUSE") {
    const pid = !killedStalePid && findPidOnPort(PORT);
    const name = pid && processNameOf(pid);
    if (pid && name && /^(server\.exe|node\.exe)$/i.test(name) && pid !== process.pid) {
      console.log(`ポート ${PORT} は前回起動した ${name}（PID ${pid}）が使用中です。終了して起動し直します…`);
      killedStalePid = true;
      try { execSync(`taskkill /F /PID ${pid}`, { windowsHide: true }); } catch (_) {}
      setTimeout(() => server.listen(PORT), 500);
      return;
    }
    console.error(`ポート ${PORT} は使用中です。他のserver.jsが起動していないか確認してください。`);
  } else console.error(err);
  pauseThenExit(1);
});

server.listen(PORT, () => {
  console.log("\n=== PDFプレゼンター 中継サーバー ===");
  console.log(`  Windows側メイン画面（このURLを開いたブラウザをZoomで共有）:`);
  console.log(`    http://localhost:${PORT}/pdf-present.html\n`);
  console.log(`  顧客表示側（プロジェクター・Zoom共有）:`);
  console.log(`    http://localhost:${PORT}/display.html\n`);
  console.log(`  iPad側（SafariでこのURLを開く）:`);
  const ips = localIPs();
  if (ips.length === 0) console.log("    （LANのIPアドレスが見つかりませんでした。WiFi接続を確認してください）");
  for (const ip of ips) console.log(`    http://${ip}:${PORT}/remote.html`);
  console.log("\n  （このウィンドウは起動したままにしてください。閉じると接続が切れます）\n");
});
