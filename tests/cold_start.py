"""Usage: python tests/cold_start.py http://127.0.0.1:5080/ [--baseline]"""
import argparse
import json
import time
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright

parser = argparse.ArgumentParser()
parser.add_argument("url")
parser.add_argument("--baseline", action="store_true")
args = parser.parse_args()
origin = urlsplit(args.url)
if origin.hostname not in ("localhost", "127.0.0.1"):
    parser.error("Use an isolated local server")

with sync_playwright() as pw:
    browser = pw.chromium.launch(channel="msedge")
    page = browser.new_page(locale="zh-CN", service_workers="block")
    page.route("**/*", lambda r: r.continue_() if urlsplit(r.request.url).netloc == origin.netloc else r.abort())
    network = page.context.new_cdp_session(page)
    network.send("Network.enable")
    network.send("Network.emulateNetworkConditions", dict(
        offline=False, latency=150, downloadThroughput=128000, uploadThroughput=64000))
    sizes, urls = [], []
    network.on("Network.loadingFinished", lambda e: sizes.append(e["encodedDataLength"]))
    page.on("request", lambda r: urls.append(r.url))
    start = time.monotonic()
    response = page.goto(args.url, wait_until="commit")
    assert response.ok, response.status
    page.locator("h1,h2").filter(has_text="Verdure MCP" if args.baseline else "绿荫工具桥").first.wait_for(timeout=90000)
    elapsed = time.monotonic() - start
    page.wait_for_load_state("networkidle")
    print(json.dumps(dict(hero_seconds=round(elapsed, 3), requests=len(sizes), bytes=sum(sizes))))
    if not args.baseline:
        assert "绿荫工具桥" in page.locator("h1").inner_text() and "<h1" in response.text()
        assert not any(".wasm" in url or "_framework/" in url for url in urls)
        assert sum(sizes) < 150_000
        assert elapsed < 4
    browser.close()
