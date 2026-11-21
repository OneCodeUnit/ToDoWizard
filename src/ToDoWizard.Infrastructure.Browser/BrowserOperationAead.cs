using Microsoft.JSInterop;
using ToDoWizard.Cryptography;

namespace ToDoWizard.Infrastructure.Browser;

public sealed class BrowserOperationAead(IJSRuntime js) : IOperationAead, IAsyncDisposable
{
    private Task<IJSObjectReference>? module;

    public async ValueTask<byte[]> SealAsync(byte[] rootKey, OperationAeadContext context, byte[] plaintext) =>
        await (await GetModuleAsync()).InvokeAsync<byte[]>("sealOperation", rootKey, context.Salt, context.KeyInfo,
            context.Nonce, context.AssociatedData, plaintext);

    public async ValueTask<byte[]?> OpenAsync(byte[] rootKey, OperationAeadContext context, byte[] ciphertext) =>
        await (await GetModuleAsync()).InvokeAsync<byte[]?>("openOperation", rootKey, context.Salt, context.KeyInfo,
            context.Nonce, context.AssociatedData, ciphertext);

    public async ValueTask DisposeAsync()
    {
        if (module is { } loading)
        {
            var reference = await loading;
            await reference.DisposeAsync();
        }
    }

    private Task<IJSObjectReference> GetModuleAsync() => module ??= js.InvokeAsync<IJSObjectReference>("import",
        "./_content/ToDoWizard.Infrastructure.Browser/operation-crypto.js").AsTask();
}
