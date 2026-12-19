import base64
import hashlib
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
import unittest
import uuid

from playwright.sync_api import expect, sync_playwright

from test_web import ROOT, WebServerTest


@unittest.skipUnless(os.environ.get("TDW_TEST_POSTGRES"), "Set TDW_TEST_POSTGRES to run browser sync tests")
class BrowserSyncTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        scratch = tempfile.TemporaryDirectory()
        cls.addClassCleanup(scratch.cleanup)
        location = Path(scratch.name)
        certificate = location / "localhost.pem"
        private_key = location / "localhost.key"
        subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                        "-subj", "/CN=localhost", "-out", str(certificate), "-keyout", str(private_key)],
                       capture_output=True, check=True)
        public_pem = subprocess.check_output(["openssl", "x509", "-in", str(certificate), "-pubkey", "-noout"])
        public_der = subprocess.run(["openssl", "pkey", "-pubin", "-outform", "DER"],
                                    input=public_pem, capture_output=True, check=True).stdout
        cls.test_cert = base64.b64encode(hashlib.sha256(public_der).digest()).decode()
        env = {
            **os.environ,
            "ConnectionStrings__PostgreSql": os.environ["TDW_TEST_POSTGRES"],
            "Registration__Enabled": "true",
            "Session__KeyDirectory": str(location / "session-keys"),
            "Web__Root": str(ROOT / "src/ToDoWizard.Web/bin/Release/net10.0/publish/wwwroot"),
            "ASPNETCORE_URLS": "https://127.0.0.1:0",
            "ASPNETCORE_Kestrel__Certificates__Default__Path": str(certificate),
            "ASPNETCORE_Kestrel__Certificates__Default__KeyPath": str(private_key),
            "Logging__LogLevel__Microsoft.EntityFrameworkCore": "Warning",
        }
        command = ["dotnet", "run", "--project", "src/ToDoWizard.Server",
                   "--configuration", "Release", "--no-build", "--no-launch-profile"]
        cls.server_env = env
        cls.server_command = command
        subprocess.run([*command, "--", "--migrate"], cwd=ROOT, env=env, check=True, timeout=30)
        log_path = location / "server.log"
        with log_path.open("wb") as log:
            server = subprocess.Popen(command, cwd=ROOT, env=env, stdout=log, stderr=subprocess.STDOUT,
                                      start_new_session=True)
        cls.addClassCleanup(WebServerTest.stop_server, server)
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline and server.poll() is None:
            output = log_path.read_text(encoding="utf-8", errors="replace")
            match = re.search(r"Now listening on: (https://127\.0\.0\.1:\d+)", output)
            if match:
                cls.base_url = match.group(1)
                return
            time.sleep(0.1)
        raise RuntimeError(log_path.read_text(encoding="utf-8", errors="replace"))

    @staticmethod
    def settings(page):
        page.get_by_role("button", name="Настройки", exact=True).click()
        return page.get_by_role("region", name="Синхронизация")

    @staticmethod
    def all_tasks(page):
        page.get_by_role("button", name=re.compile("^Все задачи")).click()

    @staticmethod
    def task(page, title):
        return page.locator(".task-details").filter(has=page.get_by_text(title, exact=True))

    @staticmethod
    def login(panel, username, register=False):
        if register:
            panel.get_by_role("button", name="Зарегистрироваться").click()
        panel.get_by_label("Имя пользователя").fill(username)
        panel.get_by_label("Пароль").fill("Browser-fixture-only-48!")
        panel.get_by_role("button", name="Создать аккаунт" if register else "Войти", exact=True).click()

    @staticmethod
    def unlock(panel, code):
        panel.get_by_label("Ключ восстановления", exact=True).fill(code)
        panel.get_by_role("button", name="Разблокировать синхронизацию").click()

    @staticmethod
    def synced(page):
        expect(page.get_by_role("contentinfo").get_by_text("Синхронизировано", exact=True)).to_be_visible(timeout=25_000)

    @staticmethod
    def journal_cursor(page):
        return page.evaluate("""() => new Promise((resolve, reject) => {
            const open = indexedDB.open('ToDoWizard');
            open.onerror = () => reject(open.error);
            open.onsuccess = () => {
                const db = open.result;
                const tx = db.transaction(['settings', 'syncState']);
                tx.oncomplete = () => db.close();
                tx.onerror = () => reject(tx.error);
                const profile = tx.objectStore('settings').get('profile');
                profile.onsuccess = () => {
                    const journal = tx.objectStore('syncState').get('journal:' + profile.result.vaultId);
                    journal.onsuccess = () => resolve(journal.result.cursor);
                };
            };
        })""")

    def test_two_profiles_recover_merge_retry_and_delete(self):
        username = f"browser-{uuid.uuid4().hex}"
        with sync_playwright() as playwright, playwright.chromium.launch(
            args=[f"--ignore-certificate-errors-spki-list={self.test_cert}"],
        ) as browser:
            with browser.new_context(ignore_https_errors=True) as one, browser.new_context() as two:
                a = one.new_page()
                b = two.new_page()
                a.goto(self.base_url)
                b.goto(self.base_url)
                a.get_by_role("button", name="Создать список", exact=True).click()
                a.get_by_label("Название списка").fill("Работа")
                a.get_by_role("button", name="Сохранить список").click()
                expect(a.get_by_role("heading", name="Работа")).to_be_visible()
                expect(a.get_by_text("Офлайн-запуск готов", exact=True)).to_be_visible(timeout=20_000)
                one.set_offline(True)
                a.get_by_role("button", name="Новая задача").click()
                a.get_by_label("Название задачи").fill("До снимка")
                a.get_by_label("Заметка").fill("Первая заметка")
                a.get_by_role("button", name="Сохранить задачу").click()
                expect(self.task(a, "До снимка")).to_be_visible()
                one.set_offline(False)

                panel = self.settings(a)
                self.login(panel, username, register=True)
                panel.get_by_role("button", name="Создать ключ восстановления").click()
                code = panel.get_by_label("Ключ восстановления", exact=True).input_value()
                panel.get_by_label("Повторите сохранённый ключ").fill(code)
                panel.get_by_role("checkbox", name="Скопировать локальные списки и задачи в аккаунт").check()
                with a.expect_response(lambda response: response.url.endswith("/snapshots")
                                       and response.request.method == "POST", timeout=25_000) as initial:
                    panel.get_by_role("button", name="Подтвердить и подключить").click()
                self.assertEqual(201, initial.value.status)
                checkpoint = initial.value.request.post_data_json["position"]
                self.synced(a)
                self.all_tasks(a)
                self.task(a, "До снимка").click()
                a.get_by_label("Название задачи").fill("Черновик")
                a.get_by_role("button", name="Сохранить задачу").click()
                expect(self.task(a, "Черновик")).to_be_visible()
                self.synced(a)

                reads = []
                b.on("request", lambda request: reads.append(request.url) if request.method == "GET" else None)
                panel = self.settings(b)
                self.login(panel, username)
                self.unlock(panel, "TDW1-wrong")
                expect(panel.get_by_role("alert")).to_have_text("Не удалось подтвердить ключ восстановления.")
                self.unlock(panel, code)
                self.synced(b)
                self.all_tasks(a)
                self.all_tasks(b)
                expect(self.task(b, "Черновик")).to_be_visible()
                self.assertTrue(any("snapshots/latest?formatVersion=1" in url for url in reads))
                self.assertTrue(any(f"changes?after={checkpoint}&limit=100" in url for url in reads))
                self.assertFalse(any("changes?after=0&limit=100" in url for url in reads))

                one.set_offline(True)
                two.set_offline(True)
                self.task(a, "Черновик").click()
                a.get_by_label("Название задачи").fill("Итог")
                a.get_by_role("button", name="Сохранить задачу").click()
                expect(self.task(a, "Итог")).to_be_visible()
                self.task(b, "Черновик").click()
                b.get_by_label("Заметка").fill("Из второго профиля")
                b.get_by_role("button", name="Сохранить задачу").click()
                expect(self.task(b, "Черновик")).to_contain_text("Из второго профиля")
                expect(b.get_by_role("contentinfo").get_by_text("Ожидает отправки", exact=True)).to_be_visible()
                two.set_offline(False)
                self.synced(b)
                previous_cursor = self.journal_cursor(b)
                b.evaluate("""() => {
                    const put = IDBObjectStore.prototype.put;
                    IDBObjectStore.prototype.put = function(value, key) {
                        if (this.name === 'syncState' && typeof key === 'string' && key.startsWith('journal:')) {
                            throw new DOMException('Test quota error', 'QuotaExceededError');
                        }
                        return put.apply(this, arguments);
                    };
                    window.restoreCommit = () => { IDBObjectStore.prototype.put = put; };
                }""")

                dropped = []

                def drop_first_confirmation(route):
                    if route.request.method != "POST" or dropped:
                        route.continue_()
                        return
                    response = route.fetch()
                    dropped.append((response.status, route.request.post_data_json))
                    one.set_offline(True)
                    route.abort()

                a.route("**/api/sync/v1/vaults/*/changes", drop_first_confirmation)
                one.set_offline(False)
                expect(b.get_by_role("contentinfo").get_by_text("Ошибка синхронизации", exact=True)).to_be_visible(timeout=25_000)
                self.assertEqual(previous_cursor, self.journal_cursor(b))
                expect(self.task(b, "Черновик")).to_contain_text("Из второго профиля")
                b.evaluate("() => window.restoreCommit()")
                self.settings(b).get_by_role("button", name="Синхронизировать сейчас").click()
                self.all_tasks(b)
                expect(self.task(b, "Итог")).to_contain_text("Из второго профиля", timeout=25_000)
                self.assertEqual(200, dropped[0][0])
                a.unroute("**/api/sync/v1/vaults/*/changes", drop_first_confirmation)
                a.reload()
                expect(self.task(a, "Итог")).to_be_visible(timeout=20_000)
                replays = []

                def observe_retry(route):
                    if route.request.method == "POST":
                        replays.append(route.request.post_data_json)
                    route.continue_()

                a.route("**/api/sync/v1/vaults/*/changes", observe_retry)
                one.set_offline(False)
                panel = self.settings(a)
                self.unlock(panel, code)
                self.synced(a)
                self.assertEqual([dropped[0][1]], replays)
                self.all_tasks(a)
                expect(self.task(a, "Итог")).to_contain_text("Из второго профиля")

                one.set_offline(True)
                two.set_offline(True)
                self.task(b, "Итог").click()
                b.get_by_label("Название задачи").fill("Запоздалая правка")
                b.get_by_role("button", name="Сохранить задачу").click()
                expect(self.task(b, "Запоздалая правка")).to_be_visible()
                self.task(a, "Итог").click()
                a.get_by_role("button", name="Удалить задачу").click()
                expect(self.task(a, "Итог")).to_have_count(0)
                one.set_offline(False)
                self.synced(a)
                two.set_offline(False)
                expect(self.task(b, "Запоздалая правка")).to_have_count(0, timeout=25_000)
                self.synced(b)

                one.set_offline(True)
                two.set_offline(True)
                a.get_by_role("navigation", name="Мои списки").get_by_role("button", name=re.compile("^Работа")).click()
                a.get_by_role("button", name="Изменить список").click()
                a.get_by_role("button", name="Удалить список").click()
                expect(a.get_by_role("heading", name="Создайте первый список")).to_be_visible()
                b.get_by_role("navigation", name="Мои списки").get_by_role("button", name=re.compile("^Работа")).click()
                b.get_by_role("button", name="Новая задача").click()
                b.get_by_label("Название задачи").fill("Задача без списка")
                b.get_by_role("button", name="Сохранить задачу").click()
                expect(self.task(b, "Задача без списка")).to_be_visible()
                one.set_offline(False)
                self.synced(a)
                two.set_offline(False)
                b.get_by_role("button", name=re.compile("^Без списка")).click(timeout=25_000)
                self.task(b, "Задача без списка").click()
                b.get_by_label("Заметка").fill("Правка без переноса")
                b.get_by_role("button", name="Сохранить задачу").click()
                expect(self.task(b, "Задача без списка")).to_contain_text("Правка без переноса")
                self.task(b, "Задача без списка").click()
                b.get_by_role("button", name="Удалить задачу").click()
                expect(self.task(b, "Задача без списка")).to_have_count(0)
                b.get_by_role("button", name="Отменить удаление").click()
                expect(self.task(b, "Задача без списка")).to_contain_text("Правка без переноса")
                self.synced(b)

                subprocess.run([*self.server_command, "--", "--rotate-journal-epochs"], cwd=ROOT, env=self.server_env,
                               check=True, timeout=30)
                panel = self.settings(b)
                expect(panel.get_by_label("Имя пользователя")).to_be_visible(timeout=25_000)
                self.login(panel, username)
                self.unlock(panel, code)
                verify = panel.get_by_role("button", name="Проверить восстановленный журнал")
                verify.click(timeout=25_000)
                self.synced(b)
                panel.get_by_role("button", name="Создать снимок").click()
                expect(panel.get_by_text("Зашифрованный снимок сохранён.", exact=True)).to_be_visible()

                self.settings(b).get_by_role("button", name="Выйти из аккаунта").click()
                self.all_tasks(b)
                expect(b.get_by_role("button", name="Создать список", exact=True)).to_be_visible()
                panel = self.settings(b)
                self.login(panel, f"separate-{uuid.uuid4().hex}", register=True)
                panel.get_by_role("button", name="Создать ключ восстановления").click()
                other_code = panel.get_by_label("Ключ восстановления", exact=True).input_value()
                panel.get_by_label("Повторите сохранённый ключ").fill(other_code)
                panel.get_by_role("button", name="Подтвердить и подключить").click()
                self.synced(b)
                self.all_tasks(b)
                expect(b.get_by_role("button", name="Создать список", exact=True)).to_be_visible()
                self.settings(a).get_by_role("button", name="Выйти из аккаунта").click()
                self.all_tasks(a)
                expect(self.task(a, "До снимка")).to_be_visible()

    def test_two_offline_completions_converge_to_one_occurrence(self):
        username = f"repeat-{uuid.uuid4().hex}"
        with sync_playwright() as playwright, playwright.chromium.launch(
            args=[f"--ignore-certificate-errors-spki-list={self.test_cert}"],
        ) as browser:
            with browser.new_context() as one, browser.new_context() as two:
                a = one.new_page()
                b = two.new_page()
                a.goto(self.base_url)
                b.goto(self.base_url)
                a.get_by_role("button", name="Создать список", exact=True).click()
                a.get_by_label("Название списка").fill("Календарь")
                a.get_by_role("button", name="Сохранить список").click()
                expect(a.get_by_role("heading", name="Календарь")).to_be_visible()
                a.get_by_role("button", name="Новая задача").click()
                a.get_by_label("Название задачи").fill("Месячный отчёт")
                a.get_by_label("Заметка").fill("Шаблон заметки")
                a.get_by_label("Дата", exact=True).fill("2028-01-31")
                a.get_by_label("Повторение", exact=True).select_option(label="По месяцам")
                a.get_by_label("Повторять до").fill("2028-03-31")
                a.get_by_role("button", name="Сохранить задачу").click()
                expect(self.task(a, "Месячный отчёт").locator("time")).to_have_attribute("datetime", "2028-01-31")

                panel = self.settings(a)
                self.login(panel, username, register=True)
                panel.get_by_role("button", name="Создать ключ восстановления").click()
                code = panel.get_by_label("Ключ восстановления", exact=True).input_value()
                panel.get_by_label("Повторите сохранённый ключ").fill(code)
                panel.get_by_role("checkbox", name="Скопировать локальные списки и задачи в аккаунт").check()
                panel.get_by_role("button", name="Подтвердить и подключить").click()
                self.synced(a)
                panel = self.settings(b)
                self.login(panel, username)
                self.unlock(panel, code)
                self.synced(b)
                self.all_tasks(a)
                self.all_tasks(b)

                one.set_offline(True)
                two.set_offline(True)
                for page in [a, b]:
                    page.get_by_role("button", name="Завершить задачу «Месячный отчёт»").click()
                    expect(self.task(page, "Месячный отчёт").locator("time")).to_have_attribute("datetime", "2028-02-29")
                self.task(a, "Месячный отчёт").click()
                a.get_by_label("Название задачи").fill("Разовый отчёт")
                a.get_by_label("Заметка").fill("Разовая заметка")
                a.get_by_role("button", name="Сохранить задачу").click()
                expect(self.task(a, "Разовый отчёт")).to_contain_text("Разовая заметка")
                one.set_offline(False)
                self.synced(a)
                two.set_offline(False)
                expect(self.task(b, "Разовый отчёт")).to_contain_text("Разовая заметка", timeout=25_000)
                expect(b.locator(".task-details")).to_have_count(1)
                self.synced(b)

                b.get_by_role("button", name="Завершить задачу «Разовый отчёт»").click()
                expect(self.task(b, "Месячный отчёт").locator("time")).to_have_attribute("datetime", "2028-03-31")
                expect(self.task(b, "Месячный отчёт")).to_contain_text("Шаблон заметки")
                self.synced(b)
                expect(self.task(a, "Месячный отчёт").locator("time")).to_have_attribute("datetime", "2028-03-31", timeout=25_000)
                b.get_by_role("button", name="Завершить задачу «Месячный отчёт»").click()
                expect(b.locator(".task-details")).to_have_count(0)
                self.synced(b)
                expect(a.locator(".task-details")).to_have_count(0, timeout=25_000)
