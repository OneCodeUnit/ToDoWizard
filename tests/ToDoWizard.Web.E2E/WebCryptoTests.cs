using System.Text.Json;
using Microsoft.Playwright;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ToDoWizard.Web.E2E;

[TestClass, TestCategory("Browser")]
public sealed class WebCryptoTests
{
    [TestMethod]
    public async Task WebCryptoMatchesNativeVectorAndRejectsTampering()
    {
        var path = Path.Combine(TestHosts.Repository, "tests/ToDoWizard.Cryptography.Tests/TestData/operation-crypto-v1.json");
        using var vector = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        await using var browser = await (await TestHosts.Playwright.Value).Chromium.LaunchAsync();
        var page = await browser.NewPageAsync();
        await page.RouteAsync("**/crypto-test", route => route.FulfillAsync(new()
        {
            ContentType = "text/html",
            Body = "<title>Crypto test</title>",
        }));
        await page.GotoAsync($"{await TestHosts.DevUrlAsync()}/crypto-test");
        var results = await page.EvaluateAsync<JsonElement>("""
            async (vector) => {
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
            }
            """, vector.RootElement);

        Assert.AreEqual(vector.RootElement.GetProperty("ciphertext").GetString(), results.GetProperty("ciphertext").GetString());
        Assert.AreEqual(vector.RootElement.GetProperty("plaintext").GetString(), results.GetProperty("plaintext").GetString());
        Assert.IsTrue(results.GetProperty("erased").GetBoolean());
        Assert.IsTrue(results.GetProperty("rejectsAad").GetBoolean());
        Assert.IsTrue(results.GetProperty("rejectsCiphertext").GetBoolean());
        Assert.IsTrue(results.GetProperty("rejectsKey").GetBoolean());
    }
}
