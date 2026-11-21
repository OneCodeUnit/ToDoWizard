import os
from pathlib import Path
import re
import signal
import subprocess
import tempfile
import time
import unittest
from urllib.request import ProxyHandler, build_opener


ROOT = Path(__file__).resolve().parents[2]
LOOPBACK = build_opener(ProxyHandler({}))


class WebServerTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        log_dir = tempfile.TemporaryDirectory()
        cls.addClassCleanup(log_dir.cleanup)
        log_path = Path(log_dir.name) / "dev-server.log"

        with log_path.open("wb") as log:
            server = subprocess.Popen(
                ["dotnet", "run", "--project", "src/ToDoWizard.Web",
                 "--configuration", "Release", "--no-build", "--no-launch-profile"],
                cwd=ROOT,
                env={**os.environ, "ASPNETCORE_URLS": "http://127.0.0.1:0",
                     "ASPNETCORE_ENVIRONMENT": "Development"},
                stdout=log,
                stderr=subprocess.STDOUT,
                start_new_session=True,
            )
        cls.addClassCleanup(cls.stop_server, server)

        deadline = time.monotonic() + 30
        while time.monotonic() < deadline and server.poll() is None:
            output = log_path.read_text(encoding="utf-8", errors="replace")
            match = re.search(r"Now listening on: (http://127\.0\.0\.1:\d+)", output)
            if match:
                cls.base_url = match.group(1)
                return
            time.sleep(0.1)

        raise RuntimeError(log_path.read_text(encoding="utf-8", errors="replace"))

    @staticmethod
    def stop_server(server):
        try:
            os.killpg(server.pid, signal.SIGTERM)
        except ProcessLookupError:
            pass
        try:
            server.wait(timeout=5)
        except subprocess.TimeoutExpired:
            os.killpg(server.pid, signal.SIGKILL)
            server.wait()


class WebSmokeTests(WebServerTest):
    def test_index_and_webassembly_boot_assets_are_served(self):
        with LOOPBACK.open(f"{self.base_url}/", timeout=10) as response:
            self.assertEqual(response.headers.get_content_type(), "text/html")
            html = response.read().decode("utf-8")
        self.assertIn("<title>ToDoWizard</title>", html)
        self.assertIn('id="app"', html)
        boot_script = re.search(r'src="(_framework/blazor\.webassembly\.[\w-]+\.js)"', html)
        self.assertIsNotNone(boot_script, "Missing fingerprinted Blazor boot script")
        assets = {
            f"/{boot_script.group(1)}": {"application/javascript", "text/javascript"},
            "/app.css": {"text/css"},
        }
        for path, content_types in assets.items():
            with self.subTest(path=path), LOOPBACK.open(f"{self.base_url}{path}", timeout=10) as response:
                self.assertIn(response.headers.get_content_type(), content_types)
                self.assertTrue(response.read(1))
