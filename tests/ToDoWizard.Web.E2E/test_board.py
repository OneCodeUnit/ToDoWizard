from playwright.sync_api import expect, sync_playwright

from test_web import WebServerTest


class TaskBoardTests(WebServerTest):
    @classmethod
    def setUpClass(cls):
        super().setUpClass()
        cls.playwright = sync_playwright().start()
        cls.addClassCleanup(cls.playwright.stop)
        cls.browser = cls.playwright.chromium.launch()
        cls.addClassCleanup(cls.browser.close)

    def setUp(self):
        self.context = self.browser.new_context(timezone_id="Europe/Moscow", reduced_motion="reduce")
        self.addCleanup(self.context.close)
        self.page = self.context.new_page()

    def add_list(self, name):
        self.page.get_by_role("button", name="Новый список", exact=True).click()
        field = self.page.get_by_label("Название списка")
        expect(field).to_be_focused()
        field.fill(name)
        self.page.get_by_role("button", name="Сохранить список").click()
        expect(self.page.get_by_role("heading", name=name, exact=True)).to_be_visible()

    def test_task_workflow_on_desktop(self):
        self.page.goto(self.base_url)
        self.add_list("Дом")
        self.add_list("Работа")

        page = self.page
        page.get_by_role("button", name="Новая задача").click()
        expect(page.get_by_label("Название задачи")).to_be_focused()
        page.get_by_label("Название задачи").fill("Купить книги")
        page.get_by_label("Заметка").fill("Проверить каталог")
        page.get_by_label("Дата", exact=True).fill("2026-11-30")
        page.get_by_label("Время", exact=True).fill("08:30")
        page.get_by_role("checkbox", name="Важная задача").check()
        page.get_by_role("button", name="Сохранить задачу").click()
        expect(page.get_by_text("Купить книги", exact=True)).to_be_visible()
        expect(page.get_by_text("08:30", exact=False)).to_be_visible()

        page.get_by_role("button", name="Купить книги", exact=False).filter(has_text="Проверить каталог").click()
        page.get_by_label("Список", exact=True).select_option(label="Дом")
        page.get_by_role("button", name="Сохранить задачу").click()
        expect(page.get_by_text("Купить книги", exact=True)).to_have_count(0)
        page.get_by_label("Поиск задач").fill("каталог")
        expect(page.get_by_text("Купить книги", exact=True)).to_be_visible()
        page.get_by_role("button", name="Завершить задачу «Купить книги»").click()
        page.get_by_role("navigation", name="Обзоры").get_by_role("button", name="Завершено", exact=False).click()
        expect(page.get_by_text("Купить книги", exact=True)).to_be_visible()
        page.get_by_role("button", name="Вернуть задачу «Купить книги»").click()
        expect(page.get_by_text("Купить книги", exact=True)).to_have_count(0)

        page.get_by_label("Поиск задач").fill("книги")
        page.get_by_role("button", name="Купить книги", exact=False).filter(has_text="Проверить каталог").click()
        page.get_by_role("button", name="Удалить задачу").click()
        expect(page.get_by_text("Купить книги", exact=True)).to_have_count(0)
        page.get_by_role("button", name="Отменить удаление").click()
        expect(page.get_by_text("Купить книги", exact=True)).to_be_visible()

        page.get_by_role("button", name="Настройки", exact=True).click()
        page.get_by_label("Тема оформления").select_option("dark")
        expect(page.locator(".board")).to_have_attribute("data-theme", "dark")
        page.reload()
        expect(page.locator(".board")).to_have_attribute("data-theme", "dark")
        page.get_by_role("navigation", name="Мои списки").get_by_role("button", name="Дом", exact=False).click()
        expect(page.get_by_text("Купить книги", exact=True)).to_be_visible()

    def test_mobile_layout_and_keyboard_submission(self):
        page = self.page
        page.set_viewport_size({"width": 390, "height": 844})
        page.goto(self.base_url)
        page.get_by_role("button", name="Создать список", exact=True).click()
        field = page.get_by_label("Название списка")
        expect(field).to_be_focused()
        field.fill("Учёба")
        field.press("Enter")
        expect(page.get_by_role("heading", name="Учёба", exact=True)).to_be_focused()
        page.get_by_role("button", name="Новая задача").click()
        expect(page.get_by_label("Название задачи")).to_be_focused()
        self.assertEqual([390, 390], page.evaluate("[document.documentElement.clientWidth, document.documentElement.scrollWidth]"))
