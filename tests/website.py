"""Run from the repository root. Uses ephemeral Docker services and local Edge."""
import json
import os
import argparse
from pathlib import Path
import secrets
import socket
import subprocess as sp
import sys
import tempfile
import time
import urllib.request
import urllib.parse
from contextlib import ExitStack
from playwright.sync_api import sync_playwright


def port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def wait(url, process=None):
    for _ in range(180):
        if process and process.poll() is not None:
            break
        try:
            with urllib.request.urlopen(url, timeout=2) as response:
                if response.status == 200:
                    return
        except OSError:
            time.sleep(1)
    raise RuntimeError("Local service failed to start: " + url)


def container(stack, *args):
    cid = sp.check_output(["docker", "run", "-d", "--rm", *args], text=True).strip()
    stack.callback(sp.run, ["docker", "stop", "-t", "1", cid], stdout=sp.DEVNULL)
    return cid


def test_queue(postgres):
    def sql(query):
        return sp.check_output(["docker", "exec", postgres, "psql", "-U", "postgres",
                                "-v", "ON_ERROR_STOP=1", "-Atc", query], text=True).strip()

    for _ in range(15):
        if sql("SELECT count(*) FROM hangfire.server WHERE (data::json->>'WorkerCount')::int = 2") == "1":
            return
        time.sleep(1)
    raise AssertionError("Hangfire workers did not register")


def test_browser(base, password, screenshots, auth, postgres):
    def sql(query):
        return sp.check_output(["docker", "exec", postgres, "psql", "-U", "postgres",
                                "-v", "ON_ERROR_STOP=1", "-Atc", query], text=True).strip()


    with sync_playwright() as pw:
        browser = pw.chromium.launch(channel="msedge")
        for width in (375, 768, 1440):
            page = browser.new_page(locale="zh-CN", viewport={"width": width, "height": 880})
            for path in ("/", "/support"):
                assert page.goto(base + path).status == 200, path
                if path == "/":
                    assert not page.locator('a[href="/support"],a[href="/tokens"]').count()
                    assert page.locator("footer .release").inner_text().removeprefix("v").split(".")[0].isdigit()
                if path == "/" and width == 375:
                    assert page.locator("h1").evaluate(
                        "el => el.offsetHeight <= 1.5 * parseFloat(getComputedStyle(el).lineHeight)")
                if screenshots and path == "/":
                    page.screenshot(path=str(screenshots / f"home-{width}.png"), full_page=True)
                if path == "/support":
                    assert not page.locator("#donate").is_visible()
                    assert not page.locator("#qr-image").get_attribute("src")
                    if screenshots:
                        page.screenshot(path=str(screenshots / f"creator-{width}.png"), full_page=True)
                    page.locator("#show-qr").click()
                    page.locator("dialog[open]").wait_for()
                    for payment in ("wechat", "alipay"):
                        page.locator(f"button[data-src$='{payment}.JPG']").click()
                        page.wait_for_function("""() => {
                            const img = document.querySelector('#qr-image');
                            return img.complete && img.naturalWidth > 0;
                        }""")
                        assert page.locator("#qr-image").get_attribute("src").endswith(payment + ".JPG")
                        assert page.locator("dialog img:visible").count() == 1
                    page.keyboard.press("Escape")
                    page.locator("dialog").wait_for(state="hidden")
                    assert page.locator("#show-qr").evaluate("el => el === document.activeElement")
                    page.locator("#show-qr").click()
                    page.locator("#donate .close").click()
                    assert not page.locator("#donate").is_visible()
                assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), (width, path)
                assert not page.locator("antiforgerytoken").count()
                assert page.evaluate("getComputedStyle(document.body).marginTop") == "0px"
                assert page.locator("input[name=__RequestVerificationToken]").count() > 0
            page.goto(base + "/")
            assert not page.locator('a[href="/dashboard"]').count()
            if width == 375:
                challenge = page.request.get(base + "/authentication/login",
                    headers={"X-Forwarded-Proto":"https"}, max_redirects=0)
                assert challenge.status == 302
                params = urllib.parse.parse_qs(urllib.parse.urlsplit(challenge.headers["location"]).query)
                if "request_uri" in params:
                    # Keycloak PAR carries the callback server-side. Check the challenge scheme
                    # via the nonce cookie emitted with SameAsRequest in the loopback fixture.
                    assert params["request_uri"][0].startswith("urn:")
                    assert any(h["name"].lower() == "set-cookie" and "nonce" in h["value"].lower()
                               and "; secure" in h["value"].lower() for h in challenge.headers_array)
                else:
                    assert params["redirect_uri"] == [base.replace("http:", "https:") + "/authentication/login-callback"]
                assert "no-store" in page.request.get(base + "/").headers["cache-control"]
            assert page.locator(".hero img[fetchpriority]").evaluate(
                "e => e.naturalWidth > 0 && e.currentSrc.endsWith(" +
                ("'bridge-mobile.webp')" if width <= 760 else "'bridge-wide.webp')"))
            for path in ("/dashboard", "/service/11111111-1111-1111-1111-111111111111", "/profile",
                         "/tokens", "/admin/services", "/admin/users", "/admin/editor", "/hangfire/", "/hangfire/jobs/enqueued", "/logout"):
                result = page.request.get(base + path, max_redirects=0)
                assert result.status == 302 and "/authentication/login" in result.headers["location"], path
            for path in ("", "/paged", "/categories", "/11111111-1111-1111-1111-111111111111", "/admin/paged"):
                assert page.request.get(base + "/api/mcp-services" + path).status == 401
            assert page.locator(".brand img").first.evaluate("e => e.naturalWidth > 0")
            page.locator(".appearance summary").click()
            page.locator("button[value=dark]").click()
            page.locator("html[data-theme=dark]").wait_for()
            if screenshots:
                page.screenshot(path=str(screenshots / f"dark-{width}.png"), full_page=True)
            page.locator(".language summary").click()
            page.locator("button[value='en-US']").click()
            page.locator("html[lang=en-US]").wait_for()
            page.close()
        print("Responsive pages and locale passed", flush=True)
        for user in ("member", "operator"):
            page = browser.new_page(locale="zh-CN")
            page.set_default_timeout(8000)
            page.goto(base + "/dashboard?category=image")
            page.locator("#username").fill(user)
            page.locator("#password").fill(password)
            page.locator("#kc-login").click()
            page.wait_for_url(base + "/dashboard?category=image")
            page.goto(base + "/profile")
            assert user in page.locator("main").inner_text()
            assert page.locator('a[href="/hangfire/"]').count() == int(user == "operator")
            assert page.locator(".split").count() == 1
            for width in (375, 1440):
                page.set_viewport_size({"width": width, "height": 900})
                for path in ("/profile", "/tokens", "/dashboard", "/support"):
                    assert page.goto(base + path).ok
                    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), (path, width)
                    if screenshots and user == "member":
                        page.screenshot(path=str(screenshots / f"{path[1:]}-{width}.png"), full_page=True)
                assert page.locator(".sidebar").is_visible() == (width > 1060)
                page.locator(".toggle").click()
                assert page.locator(".sidebar").is_visible() == (width <= 1060)
            page.goto(base + "/")
            assert page.locator(".landing .hero a[href='/dashboard']").count() == 1
            assert page.locator("main section").evaluate_all("(xs) => xs.map(x=>x.id)") == ["","features","architecture","community","quickstart"]
            api = page.request
            for path in ("/hangfire/", "/hangfire/jobs/enqueued"):
                result = api.get(base + path, max_redirects=0)
                assert result.status == (200 if user == "operator" else 403), (path, result.status)
                if user == "operator":
                    assert "Hangfire" in result.text()
            # Only the disposable realm enables direct grants for these isolated API checks.
            grant = api.post(auth + "/realms/local/protocol/openid-connect/token", form={
                "client_id":"mcp", "grant_type":"password", "username":user, "password":password})
            assert grant.ok
            bearer = {"Authorization": "Bearer " + grant.json()["access_token"]}
            for route in ("", "/categories", "/paged?page=1&pageSize=10"):
                assert api.get(base + "/api/mcp-services" + route, headers=bearer).ok
            listing = api.get(base + "/api/mcp-services/admin/paged?page=1&pageSize=10", headers=bearer)
            assert listing.status == (200 if user == "operator" else 403), listing.status
            assert api.get(base + "/api/tokens").status == 401
            version = api.get(base + "/api/version").json()["data"]["apiVersion"]
            assert version != "Unknown" and api.get(base + "/health").json()["version"] == version
            assert api.get(base + "/api/mcp-services/paged?page=1&pageSize=10").status == 401
            assert api.get(base + "/api/mcp-services/categories").status == 401
            assert api.post(base + "/mcp").status == 401
            assert api.post(base + "/language").status == 400
            assert api.post(base + "/tokens", form={"name":"bad"}).status == 400
            if user == "member":
                for restricted in ("/admin/services", "/admin/users", "/admin/editor"):
                    assert api.get(base + restricted).status == 403
                assert not page.locator('a[href^="/admin/"]').count()
                assert api.post(base + "/manage/save").status == 403
                page.goto(base + "/tokens")
                page.locator("input[name=name]").fill("browser-test")
                page.locator("main button").first.click()
                page.locator("#secret").wait_for()
                token = page.locator("#secret").input_value()
                assert len(token) > 20

                def initialize():
                    return api.post(base + "/mcp", headers={
                        "Authorization": "Bearer " + token,
                        "Accept": "application/json, text/event-stream"
                    }, data={"jsonrpc":"2.0","id":1,"method":"initialize","params":{
                        "protocolVersion":"2025-06-18","capabilities":{},
                        "clientInfo":{"name":"regression","version":"1"}}})
                sql("INSERT INTO image_quota_usage(operation_id,account_id,usage_day,state) "
                    "SELECT 'seed-' || n,user_id,(now() AT TIME ZONE 'Asia/Shanghai')::date,'succeeded' "
                    "FROM api_tokens CROSS JOIN generate_series(1,2) n WHERE name='browser-test'")
                for attempt in range(2):
                    if attempt:
                        page.goto(base + "/tokens")
                        page.locator("input[name=name]").fill("browser-second")
                        page.locator("main button").first.click()
                        page.locator("#secret").wait_for()
                        token = page.locator("#secret").input_value()
                        assert len(token) > 20

                    connected = initialize()
                    assert connected.ok and "serverInfo" in connected.text(), connected.status
                    headers = {"Authorization":"Bearer "+token, "Accept":"application/json, text/event-stream",
                               "X-User-Id":"spoofed", "MCP-Protocol-Version":"2025-06-18"}
                    if "mcp-session-id" in connected.headers:
                        headers["Mcp-Session-Id"] = connected.headers["mcp-session-id"]
                    api.post(base+"/mcp", headers=headers, data={"jsonrpc":"2.0","method":"notifications/initialized"})
                    denied = api.post(base+"/mcp", headers=headers, data={"jsonrpc":"2.0","id":2,"method":"tools/call",
                        "params":{"name":"generate_image","arguments":{"prompt":"quota test"}}})
                    assert denied.ok and "00:00" in denied.text(), denied.text()[:350]
                assert sql("SELECT count(*) FROM image_generation_tasks") == "0"
                sql("UPDATE image_quota_usage SET usage_day=usage_day-1 WHERE operation_id LIKE 'seed-%'")
                retry = api.post(base+"/mcp", headers=headers, data={"jsonrpc":"2.0","id":3,"method":"tools/call",
                    "params":{"name":"generate_image","arguments":{"prompt":"invalid config"}}})
                assert retry.ok
                assert sql("SELECT count(*) FROM image_quota_usage q JOIN api_tokens a ON q.account_id=a.user_id "
                           "WHERE a.name='browser-test' AND q.state='failed'") == "1"
                page.goto(base + "/tokens")
                assert "0 / 2" in page.locator("main").inner_text()
                page.locator("main summary").first.click()
                with page.expect_response(lambda r: "/account/revoke/" in r.url and r.request.method == "POST") as response:
                    page.locator("main form[action^='/account/revoke/'] button").first.click()
                assert response.value.status == 302
                page.wait_for_load_state()
                assert page.locator("#secret").count() == 0
                revoked = initialize()
                assert revoked.status == 401, revoked.status
            else:
                assert api.post(base + "/manage/save").status == 400
                page.goto(base + "/admin/editor")
                for field, value in dict(name="localonly", display="Example test", category="image", route="/image/mcp").items():
                    page.locator(f"input[name={field}]").fill(value)
                page.locator(".panel button").click()
                page.wait_for_url(base + "/admin/services")
                entry = page.locator("tbody tr").filter(has_text="Example test")
                assert entry.is_visible()
                if screenshots:
                    page.screenshot(path=str(screenshots / "admin-1440.png"), full_page=True)
                edit = entry.locator("a[href^='/admin/editor']").get_attribute("href")
                entry.locator("a[href^='/service/']").click()
                page.locator("#endpoint").wait_for()
                assert page.locator("#endpoint").input_value() == "/image/mcp"
                assert api.get(base + "/api/mcp-services/admin/paged").status == 401
                if screenshots:
                    page.screenshot(path=str(screenshots / "detail-1440.png"), full_page=True)
                public = browser.new_page(java_script_enabled=False)
                assert public.request.get(page.url, max_redirects=0).status == 302
                assert public.request.get(base + "/dashboard?category=image", max_redirects=0).status == 302
                assert page.goto(base + "/dashboard?category=image").ok
                assert page.get_by_text("Example test").count() == 1
                assert public.request.get(base + "/appsettings.json").status == 404
                public.close()
                page.goto(base + edit)
                page.locator("input[name=display]").fill("Updated test")
                page.locator(".panel button").click()
                page.wait_for_url(base + "/admin/services")
                page.get_by_text("Updated test").wait_for()
                page.goto(base + edit)
                page.locator("main summary").click()
                page.locator("main details button").click()
                page.wait_for_url(base + "/admin/services")
                assert not page.get_by_text("Updated test").count()
                assert api.get(base + edit).status == 404
            page.goto(base + "/logout")
            page.locator("main button").click()
            page.wait_for_url(base + "/")
            assert api.get(base + "/profile", max_redirects=0).status == 302
            page.close()
            print(user, "passed", flush=True)
        browser.close()


def run():
    parser = argparse.ArgumentParser()
    parser.add_argument("--screenshots", type=Path)
    args = parser.parse_args()
    with ExitStack() as stack:
        temp = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        publish = temp / "app"
        sp.run(["dotnet", "publish", "src/Verdure.Mcp.Server", "-c", "Release", "--no-restore",
                "-o", str(publish), "-v:q", "-clp:ErrorsOnly"], check=True)
        assert not (publish / "appsettings.Local.json").exists()
        assert (publish / "Hangfire.PostgreSql.dll").exists()
        assert (publish / "Newtonsoft.Json.dll").exists()
        assert not list((publish / "wwwroot").rglob("*.wasm"))
        web, kc, db = port(), port(), port()
        base = f"http://127.0.0.1:{web}"
        auth = f"http://127.0.0.1:{kc}"
        password = secrets.token_hex(16)
        realm = dict(realm="local", enabled=True, sslRequired="none",
            roles={"realm": [{"name":"admin"}]},
            clients=[dict(clientId="mcp", publicClient=True, standardFlowEnabled=True, directAccessGrantsEnabled=True,
                redirectUris=[base + "/authentication/*", base.replace("http:", "https:") + "/authentication/login-callback"], attributes={"post.logout.redirect.uris": "+"},
                protocolMappers=[dict(name="audience",protocol="openid-connect",protocolMapper="oidc-audience-mapper",
                    config={"included.client.audience":"mcp","access.token.claim":"true"})])],
            users=[dict(username=u, enabled=True, emailVerified=True, email=u+"@example.org",
                firstName=u, lastName="Test", realmRoles=["admin"] if u=="operator" else [],
                credentials=[dict(type="password",value=password,temporary=False)]) for u in ("member","operator")])
        config = temp / "local-realm.json"
        config.write_text(json.dumps(realm), encoding="utf8")
        postgres = container(stack, "-p", f"127.0.0.1:{db}:5432", "-e", "POSTGRES_PASSWORD="+password, "postgres:16-alpine")
        container(stack, "-p", f"127.0.0.1:{kc}:8080", "-v", f"{config}:/opt/keycloak/data/import/local-realm.json:ro",
                  "quay.io/keycloak/keycloak:26.7.0", "start-dev", "--import-realm")
        wait(auth + "/realms/local/.well-known/openid-configuration")
        print("Isolated Keycloak ready", flush=True)
        (publish / "appsettings.json").write_text(json.dumps({
            "ConnectionStrings":{"DefaultConnection":f"Host=127.0.0.1;Port={db};Database=postgres;Username=postgres;Maximum Pool Size=8;Password={password}"},
            "KeysDirectory":str((temp / "keys").resolve()),
            "Website":{"KnownProxy":"127.0.0.1"},
            "Keycloak":{"Authority":auth,"Realm":"local","ClientId":"mcp","Audience":"mcp","RequireHttpsMetadata":False},
            "ImageGeneration":{"Provider":"OpenAICompatible","OpenAICompatible":{"ApiKey":""}},
            "Logging":{"LogLevel":{"Default":"Warning"}}, "Authentication":{"RequireToken":True,"DefaultDailyImageLimit":2}
        }), encoding="utf8")
        log = stack.enter_context((temp / "server.log").open("w+", encoding="utf8", errors="replace"))
        env = {k: v for k, v in os.environ.items() if "__" not in k and
               not k.upper().startswith(("ASPNETCORE_", "DOTNET_", "OTEL_"))}
        proc = sp.Popen(["dotnet", "Verdure.Mcp.Server.dll", "--urls", base],env=env,cwd=publish,stdout=log,stderr=sp.STDOUT)
        try:
            wait(base + "/health", proc)
            test_queue(postgres)
            sp.run(["dotnet", "run", "-c", "Release", "--project", "tests/HangfireProbe", "--", str(db)],
                   input=password + "\n", text=True, check=True)
            print("Hangfire workers, enqueue and scheduled dispatch passed", flush=True)
            sp.run([sys.executable, "tests/cold_start.py", base + "/"], check=True)
            test_browser(base, password, args.screenshots, auth, postgres)
        finally:
            proc.terminate()
            proc.wait(timeout=15)
            log.seek(0)
            for line in log:
                if ("Exception:" in line or "error CS" in line):
                    print(line.split(":")[0].strip()[:90])


if __name__ == "__main__":
    run()
