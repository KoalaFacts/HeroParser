import http from "node:http";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";

const demoDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "dist");
const prefix = "/HeroParser/demo/";
const indexFile = path.join(demoDir, "index.html");

if (!fs.existsSync(indexFile)) {
  throw new Error(
    `Browser demo build not found at ${demoDir}. Run "npm run build --prefix npm --workspace=browser-demo --legacy-peer-deps" first.`,
  );
}

const mimeTypes = {
  ".html": "text/html",
  ".js": "text/javascript",
  ".mjs": "text/javascript",
  ".css": "text/css",
  ".wasm": "application/wasm",
  ".json": "application/json",
  ".svg": "image/svg+xml",
  ".png": "image/png",
  ".ico": "image/x-icon",
  ".woff2": "font/woff2",
  ".dat": "application/octet-stream",
};

const server = http.createServer((request, response) => {
  const url = new URL(request.url, "http://localhost");
  if (!url.pathname.startsWith(prefix)) {
    response.writeHead(404);
    response.end("not found");
    return;
  }

  let relative = decodeURIComponent(url.pathname.slice(prefix.length));
  if (relative === "" || relative.endsWith("/")) {
    relative += "index.html";
  }
  const file = path.resolve(demoDir, relative);
  if (
    !file.startsWith(demoDir + path.sep) ||
    !fs.existsSync(file) ||
    fs.statSync(file).isDirectory()
  ) {
    response.writeHead(404);
    response.end(`missing ${relative}`);
    return;
  }

  response.writeHead(200, {
    "content-type": mimeTypes[path.extname(file)] ?? "application/octet-stream",
  });
  fs.createReadStream(file).pipe(response);
});

await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
const url = `http://127.0.0.1:${server.address().port}${prefix}`;
const executablePath = process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH;
const browser = await chromium.launch(executablePath ? { executablePath } : {});

try {
  const page = await browser.newPage({ viewport: { width: 1400, height: 1000 } });
  const consoleErrors = [];
  page.on("console", (message) => {
    if (message.type() === "error") consoleErrors.push(message.text());
  });
  page.on("pageerror", (error) => consoleErrors.push(`pageerror: ${error.message}`));

  await page.goto(url);
  const title = await page.title();
  if (title !== "HeroParser WASM") {
    throw new Error(`Unexpected page title: ${title}`);
  }

  await page.waitForSelector("#init-overlay", { state: "detached", timeout: 120000 });
  await page.locator("#btn-csv-parse").click();
  await page.waitForFunction(
    () => Number(document.querySelector("#csv-metric-count")?.textContent?.trim()) > 0,
    null,
    { timeout: 60000 },
  );

  const recordCount = (await page.locator("#csv-metric-count").innerText()).trim();
  const output = await page.locator("#csv-output").innerText();
  const records = JSON.parse(output);
  if (!Array.isArray(records) || recordCount !== "3" || records.length !== 3) {
    throw new Error(
      `Unexpected CSV parse result: metric count ${recordCount}, parsed ${Array.isArray(records) ? records.length : "non-array"}`,
    );
  }
  if (consoleErrors.length > 0) {
    throw new Error(`Console/page errors: ${consoleErrors.join(" | ")}`);
  }

  if (process.env.DEMO_SMOKE_SCREENSHOT) {
    await page.screenshot({ path: process.env.DEMO_SMOKE_SCREENSHOT, fullPage: true });
  }

  console.log(
    JSON.stringify({ title, recordCount, records: records.length, consoleErrors }, null, 2),
  );
} finally {
  await browser.close();
  server.close();
}
