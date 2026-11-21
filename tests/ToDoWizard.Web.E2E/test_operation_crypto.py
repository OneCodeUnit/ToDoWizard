import json
from contextlib import closing

from playwright.sync_api import sync_playwright

from test_web import ROOT, WebServerTest


VECTOR = ROOT / "tests/ToDoWizard.Cryptography.Tests/TestData/operation-crypto-v1.json"


class WebCryptoTests(WebServerTest):
    def test_web_crypto_matches_native_vector_and_rejects_tampering(self):
        vector = json.loads(VECTOR.read_text(encoding="utf-8"))
        with sync_playwright() as playwright, closing(playwright.chromium.launch()) as browser:
            page = browser.new_page()
            page.route("**/crypto-test", lambda route: route.fulfill(content_type="text/html", body="<title>Crypto test</title>"))
            page.goto(f"{self.base_url}/crypto-test")
            results = page.evaluate("""async (vector) => {
                const { sealOperation, openOperation } = await import('/_content/ToDoWizard.Infrastructure.Browser/operation-crypto.js');
                const bytes = (value) => Uint8Array.from(value.match(/../g), (pair) => Number.parseInt(pair, 16));
                const hex = (value) => [...value].map(byte => byte.toString(16).padStart(2, '0')).join('');
                const salt = bytes(vector.salt);
                const info = bytes(vector.keyInfo);
                const nonce = bytes(vector.nonce);
                const aad = bytes(vector.associatedData);
                const plaintext = new TextEncoder().encode(vector.plaintext);
                const key = bytes(vector.root);
                const encrypted = await sealOperation(key, salt, info, nonce, aad, plaintext);
                const decrypted = await openOperation(bytes(vector.root), salt, info, nonce, aad, bytes(vector.ciphertext));
                const badAad = aad.slice();
                badAad[badAad.length - 1] ^= 1;
                const badCiphertext = encrypted.slice();
                badCiphertext[badCiphertext.length - 1] ^= 1;
                const badKey = bytes(vector.root);
                badKey[0] ^= 1;
                return {
                    ciphertext: hex(encrypted), plaintext: new TextDecoder().decode(decrypted),
                    erased: key.every(value => value === 0) && plaintext.every(value => value === 0),
                    rejectsAad: await openOperation(bytes(vector.root), salt, info, nonce, badAad, encrypted) === null,
                    rejectsCiphertext: await openOperation(bytes(vector.root), salt, info, nonce, aad, badCiphertext) === null,
                    rejectsKey: await openOperation(badKey, salt, info, nonce, aad, encrypted) === null,
                };
            }""", vector)

        self.assertEqual(vector["ciphertext"], results["ciphertext"])
        self.assertEqual(vector["plaintext"], results["plaintext"])
        self.assertTrue(results["erased"])
        self.assertTrue(results["rejectsAad"])
        self.assertTrue(results["rejectsCiphertext"])
        self.assertTrue(results["rejectsKey"])
