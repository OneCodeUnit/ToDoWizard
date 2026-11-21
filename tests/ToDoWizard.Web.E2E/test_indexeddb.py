from tempfile import TemporaryDirectory
from uuid import uuid4

from playwright.sync_api import sync_playwright

from test_web import WebServerTest


class IndexedDbTests(WebServerTest):
    @classmethod
    def setUpClass(cls):
        super().setUpClass()
        cls.playwright = sync_playwright().start()
        cls.addClassCleanup(cls.playwright.stop)
        cls.browser = cls.playwright.chromium.launch()
        cls.addClassCleanup(cls.browser.close)

    def setUp(self):
        self.context = self.browser.new_context()
        self.addCleanup(self.context.close)

    def open_page(self, context):
        page = context.new_page()
        page.route("**/storage-test", lambda route: route.fulfill(content_type="text/html", body="<title>Storage test</title>"))
        page.goto(f"{self.base_url}/storage-test")
        return page

    def connect(self, page):
        page.evaluate("""async () => {
            const module = await import('/_content/ToDoWizard.Infrastructure.Browser/task-store.js');
            window.notifications = [];
            window.store = await module.openTaskStore({
                invokeMethodAsync: async (_, upgrade) => { window.notifications.push(upgrade); },
            });
        }""")

    def write(self, page, store, id, value, revision=None, operation_id=None):
        return page.evaluate("args => window.store.write(...args)",
                             [store, id, value, revision, operation_id or str(uuid4())])

    def load(self, page):
        return page.evaluate("() => window.store.load()")['value']

    def outbox(self, page):
        return page.evaluate("""() => new Promise((resolve, reject) => {
            const open = indexedDB.open('ToDoWizard');
            open.onerror = () => reject(open.error);
            open.onsuccess = () => {
                const db = open.result;
                const tx = db.transaction('outbox');
                const records = tx.objectStore('outbox').index('byRevision').getAll();
                tx.oncomplete = () => { db.close(); resolve(records.result); };
                tx.onabort = () => { db.close(); reject(tx.error); };
            };
        })""")

    def seed(self, page):
        list_id, task_id = str(uuid4()), str(uuid4())
        task = {'id': task_id, 'listId': list_id, 'title': 'Книги', 'due': {'date': '2026-11-21'}}
        self.assertEqual({'value': 1}, self.write(page, 'lists', list_id, {'id': list_id, 'name': 'Дом'}))
        return list_id, task_id, task

    def test_survives_browser_restart(self):
        with TemporaryDirectory() as profile:
            context = self.playwright.chromium.launch_persistent_context(profile)
            try:
                page = self.open_page(context)
                self.connect(page)
                list_id, task_id, task = self.seed(page)
                self.assertEqual({'value': 2}, self.write(page, 'tasks', task_id, task))
                self.assertEqual({'value': True}, page.evaluate("() => window.store.saveTheme('dark')"))
            finally:
                context.close()

            context = self.playwright.chromium.launch_persistent_context(profile)
            try:
                page = self.open_page(context)
                self.connect(page)
                snapshot = self.load(page)
                self.assertEqual('dark', snapshot['theme'])
                self.assertEqual(list_id, snapshot['lists'][0]['value']['id'])
                self.assertEqual(task, snapshot['tasks'][0]['value'])
                self.assertEqual([1, 2], [entry['revision'] for entry in self.outbox(page)])
            finally:
                context.close()

    def test_failed_outbox_write_rolls_back_task_and_revision(self):
        page = self.open_page(self.context)
        self.connect(page)
        _, task_id, task = self.seed(page)
        operation_id = self.outbox(page)[0]['id']

        self.assertEqual({'error': 'Unavailable'}, self.write(page, 'tasks', task_id, task, operation_id=operation_id))
        self.assertEqual([], self.load(page)['tasks'])
        self.assertEqual(1, len(self.outbox(page)))
        self.assertEqual({'value': 2}, self.write(page, 'tasks', task_id, task))

    def test_quota_failure_is_reported_and_persistence_denial_is_harmless(self):
        page = self.open_page(self.context)
        self.connect(page)
        _, task_id, task = self.seed(page)
        page.evaluate("""() => {
            const add = IDBObjectStore.prototype.add;
            IDBObjectStore.prototype.add = function (...args) {
                if (this.name === 'outbox') throw new DOMException('Quota exceeded', 'QuotaExceededError');
                return add.apply(this, args);
            };
            navigator.storage.persisted = async () => false;
            navigator.storage.persist = async () => false;
        }""")

        self.assertEqual({'error': 'QuotaExceeded'}, self.write(page, 'tasks', task_id, task))
        self.assertEqual([], self.load(page)['tasks'])
        self.assertEqual(1, len(self.outbox(page)))
        self.assertEqual({'value': False}, page.evaluate("() => window.store.requestPersistence()"))

    def test_two_tabs_notify_and_reject_stale_updates(self):
        first = self.open_page(self.context)
        second = self.open_page(self.context)
        self.connect(first)
        self.connect(second)
        list_id, task_id, task = self.seed(first)
        revision = self.write(first, 'tasks', task_id, task)['value']
        second.wait_for_function("() => window.notifications.includes(false)")
        self.assertEqual(revision, self.load(second)['tasks'][0]['revision'])
        second.evaluate("() => { window.notifications.length = 0; }")

        changed = {**task, 'title': 'Новые книги'}
        self.assertEqual({'value': 3}, self.write(first, 'tasks', task_id, changed, revision))
        second.wait_for_function("() => window.notifications.includes(false)")
        self.assertEqual({'error': 'Conflict'}, self.write(second, 'tasks', task_id, {**task, 'title': 'Старый ввод'}, revision))
        self.assertEqual({'error': 'ListNotEmpty'}, self.write(first, 'lists', list_id, None, 1))
        self.assertEqual({'error': 'ListMissing'}, self.write(first, 'tasks', task_id, {**changed, 'listId': str(uuid4())}, 3))
        self.assertEqual(changed, self.load(second)['tasks'][0]['value'])
        self.assertEqual(task, self.outbox(first)[-1]['before'])
        self.assertEqual({'value': 4}, self.write(first, 'tasks', task_id, None, 3))
        self.assertEqual({'value': 5}, self.write(first, 'lists', list_id, None, 1))
        self.assertEqual([], self.load(second)['lists'])

    def test_schema_upgrade_preserves_v1_data_and_closes_old_connections(self):
        page = self.open_page(self.context)
        page.evaluate("""() => new Promise((resolve, reject) => {
            const open = indexedDB.open('ToDoWizard', 1);
            open.onerror = () => reject(open.error);
            open.onupgradeneeded = () => {
                const db = open.result;
                for (const store of ['lists', 'tasks', 'outbox', 'appliedOperations']) {
                    db.createObjectStore(store, { keyPath: 'id' });
                }
                db.createObjectStore('settings');
                db.createObjectStore('syncState');
                open.transaction.objectStore('lists').put({ id: 'list', value: { id: 'list' }, revision: 1 });
                open.transaction.objectStore('tasks').put({ id: 'task', value: { id: 'task', listId: 'list' }, revision: 2 });
                open.transaction.objectStore('syncState').put(2, 'localRevision');
            };
            open.onsuccess = () => { open.result.close(); resolve(); };
        })""")
        self.connect(page)
        self.assertEqual('task', self.load(page)['tasks'][0]['value']['id'])
        self.assertEqual({'error': 'ListNotEmpty'}, self.write(page, 'lists', 'list', None, 1))

        page.evaluate("""() => new Promise((resolve, reject) => {
            const request = indexedDB.open('ToDoWizard', 3);
            request.onerror = () => reject(request.error);
            request.onsuccess = () => { request.result.close(); resolve(); };
        })""")
        page.wait_for_function("() => window.notifications.includes(true)")
        self.assertEqual({'error': 'UpgradeRequired'}, page.evaluate("() => window.store.load()"))
