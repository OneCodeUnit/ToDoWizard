import base64
from contextlib import suppress
import hashlib
import json
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import shutil
from tempfile import TemporaryDirectory
from threading import Thread
import unittest

from playwright.sync_api import expect, sync_playwright


PUBLISH_ROOT = Path(__file__).resolve().parents[2] / "src/ToDoWizard.Web/bin/Release/net10.0/publish/wwwroot"
API_PATH = "/api/pwa-probe.json"


class PublishedFilesHandler(SimpleHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    extensions_map = {**SimpleHTTPRequestHandler.extensions_map, ".webmanifest": "application/manifest+json"}

    def handle(self):
        # Chromium cancels pending installation requests after an asset fails.
        with suppress(BrokenPipeError, ConnectionResetError):
            super().handle()

    def send_head(self):
        self.directory = str(self.server.root)
        return super().send_head()

    def do_GET(self):
        if self.server.unreachable or self.path == self.server.missing_asset:
            self.send_error(503)
            return
        if self.path == API_PATH:
            payload = b'{"value":"network only"}'
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
            return
        super().do_GET()

    def end_headers(self):
        self.send_header("Cache-Control", "no-store")
        super().end_headers()

    def log_message(self, format, *args):
        pass


class PublishedFilesServer(ThreadingHTTPServer):
    request_queue_size = 128


class PublishedPwaTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if not (PUBLISH_ROOT / "service-worker-assets.js").is_file():
            raise RuntimeError("Run dotnet publish src/ToDoWizard.Web --configuration Release before the PWA tests.")

        cls.playwright = sync_playwright().start()
        cls.addClassCleanup(cls.playwright.stop)

    def setUp(self):
        self.host = PublishedFilesServer(("127.0.0.1", 0), PublishedFilesHandler)
        self.host.root = PUBLISH_ROOT
        self.host.unreachable = False
        self.host.missing_asset = None
        self.addCleanup(self.host.server_close)
        worker = Thread(target=self.host.serve_forever, daemon=True)
        worker.start()
        self.addCleanup(worker.join)
        self.addCleanup(self.host.shutdown)
        self.url = f"http://127.0.0.1:{self.host.server_port}/"

    def open_ready(self, context):
        page = context.new_page()
        page.goto(self.url)
        expect(page.get_by_text("Офлайн-запуск готов", exact=True)).to_be_visible(timeout=20_000)
        return page

    def add_list(self, page):
        page.get_by_role("button", name="Новый список", exact=True).click()
        page.get_by_label("Название списка").fill("Локальный список")
        page.get_by_role("button", name="Сохранить список").click()
        expect(page.get_by_role("heading", name="Локальный список", exact=True)).to_be_visible()

    def open_list(self, page):
        page.get_by_role("navigation", name="Мои списки").get_by_role("button", name="Локальный список").click()

    def add_task(self, page, title):
        page.get_by_role("button", name="Новая задача").click()
        page.get_by_label("Название задачи").fill(title)
        page.get_by_role("button", name="Сохранить задачу").click()
        expect(page.get_by_text(title, exact=True)).to_be_visible()

    def test_manifest_and_offline_browser_restart(self):
        with TemporaryDirectory() as profile:
            context = self.playwright.chromium.launch_persistent_context(profile)
            try:
                page = self.open_ready(context)
                session = context.new_cdp_session(page)
                self.assertEqual([], session.send("Page.getInstallabilityErrors")["installabilityErrors"])
                manifest = json.loads(session.send("Page.getAppManifest")["data"])
                self.assertEqual("standalone", manifest["display"])
                self.add_list(page)
                self.assertEqual("network only", page.evaluate("path => fetch(path).then(r => r.json()).then(r => r.value)", API_PATH))

                self.host.unreachable = True
                context.set_offline(True)
                expect(page.get_by_text("Без сети", exact=True)).to_be_visible()
                self.assertFalse(page.evaluate("path => caches.match(path).then(Boolean)", API_PATH))
                self.assertFalse(page.evaluate("path => fetch(path).then(() => true, () => false)", API_PATH))

                self.add_task(page, "Создана офлайн")
            finally:
                context.close()

            context = self.playwright.chromium.launch_persistent_context(profile, offline=True)
            try:
                page = self.open_ready(context)
                expect(page.get_by_text("Без сети", exact=True)).to_be_visible()
                self.open_list(page)
                page.get_by_role("button", name="Создана офлайн", exact=True).click()
                page.get_by_label("Название задачи").fill("Изменена после перезапуска")
                page.get_by_role("button", name="Сохранить задачу").click()
                expect(page.get_by_text("Изменена после перезапуска", exact=True)).to_be_visible()
                page.reload()
                self.open_list(page)
                expect(page.get_by_text("Изменена после перезапуска", exact=True)).to_be_visible()
            finally:
                context.close()

    def test_failed_and_successful_updates_keep_local_data(self):
        browser = self.playwright.chromium.launch()
        self.addCleanup(browser.close)
        context = browser.new_context()
        self.addCleanup(context.close)
        first = self.open_ready(context)
        self.add_list(first)
        self.add_task(first, "Сохранена до обновления")
        second = self.open_ready(context)
        self.open_list(second)
        # Let the browser finish the background check triggered by opening the second tab.
        second.evaluate("async () => (await navigator.serviceWorker.getRegistration()).update().then(() => {})")

        updated = TemporaryDirectory()
        self.addCleanup(updated.cleanup)
        second_release = Path(updated.name) / "wwwroot"
        shutil.copytree(PUBLISH_ROOT, second_release)
        index_file = second_release / "index.html"
        index_file.write_text(index_file.read_text().replace("</head>", '<meta name="test-release" content="updated"></head>'))
        asset_manifest = second_release / "service-worker-assets.js"
        source = asset_manifest.read_text().strip()
        assets = json.loads(source.removeprefix("self.assetsManifest = ").removesuffix(";"))
        assets["version"] += "-updated"
        index_asset = next(asset for asset in assets["assets"] if asset["url"] == "index.html")
        digest = base64.b64encode(hashlib.sha256(index_file.read_bytes()).digest()).decode("ascii")
        index_asset["hash"] = f"sha256-{digest}"
        asset_manifest.write_text(f"self.assetsManifest = {json.dumps(assets)};\n")
        self.host.missing_asset = "/icons/icon-192.png"
        self.host.root = second_release
        first.get_by_role("button", name="Проверить обновления").click()
        expect(first.get_by_text("Не удалось загрузить обновление.", exact=False)).to_be_visible(timeout=20_000)
        expect(first.get_by_role("heading", name="Локальный список", exact=True)).to_be_visible()
        self.assertIsNone(first.evaluate("async () => (await navigator.serviceWorker.getRegistration()).waiting"))

        self.host.missing_asset = None
        first.get_by_role("button", name="Проверить обновления").click()
        expect(first.get_by_text("Обновление готово.", exact=False)).to_be_visible(timeout=20_000)
        first.close()
        self.assertEqual(0, second.locator('meta[name="test-release"]').count())
        self.assertTrue(second.evaluate("async () => Boolean((await navigator.serviceWorker.getRegistration()).waiting)"))
        second.close()

        page = self.open_ready(context)
        self.assertEqual("updated", page.locator('meta[name="test-release"]').get_attribute("content"))
        self.open_list(page)
        expect(page.get_by_text("Сохранена до обновления", exact=True)).to_be_visible()
