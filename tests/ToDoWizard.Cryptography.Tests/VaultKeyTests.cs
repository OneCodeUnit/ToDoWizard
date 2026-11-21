using Microsoft.VisualStudio.TestTools.UnitTesting;
using ToDoWizard.Sync;

namespace ToDoWizard.Cryptography.Tests;

[TestClass]
public sealed class VaultKeyTests
{
    [TestMethod]
    public void NewVaultRequiresMatchingRecoveryCodeAndTransfersTheKeyOnlyOnce()
    {
        var vault = Guid.NewGuid();
        using var setup = PendingVaultSetup.Begin(vault);
        using var another = PendingVaultSetup.Begin(vault);
        var code = setup.GetRecoveryCode();
        var otherCode = another.GetRecoveryCode();
        Assert.AreNotEqual(code, otherCode);
        Assert.ThrowsExactly<InvalidRecoveryCodeException>(() => setup.ConfirmSaved(otherCode));
        Assert.ThrowsExactly<InvalidRecoveryCodeException>(() => setup.ConfirmSaved(""));

        using var confirmed = setup.ConfirmSaved($"\n {code} \n");
        Assert.AreEqual(vault, confirmed.VaultId);
        Assert.AreEqual(1, confirmed.Version);
        Assert.ThrowsExactly<InvalidOperationException>(() => setup.ConfirmSaved(code));
        Assert.ThrowsExactly<InvalidOperationException>(() => setup.GetRecoveryCode());
    }

    [TestMethod]
    public async Task RestorationRejectsTyposWrongVaultAndUnknownFormat()
    {
        var vault = Guid.NewGuid();
        using var setup = PendingVaultSetup.Begin(vault);
        var code = setup.GetRecoveryCode();
        var typo = code[..32] + (code[32] == 'A' ? 'B' : 'A') + code[33..];
        var cipher = new OperationCipher(new NativeOperationAead());
        var envelope = new OperationEnvelope(1, vault, Guid.NewGuid(), Guid.NewGuid(), 1, [1], [1]);
        await Assert.ThrowsExactlyAsync<InvalidRecoveryCodeException>(() => cipher.RecoverAsync(vault, typo, envelope).AsTask());
        await Assert.ThrowsExactlyAsync<InvalidRecoveryCodeException>(() => cipher.RecoverAsync(vault, "TDW2-" + code[5..], envelope).AsTask());
        await Assert.ThrowsExactlyAsync<InvalidRecoveryCodeException>(() => cipher.RecoverAsync(Guid.NewGuid(), code, envelope).AsTask());
    }

    [TestMethod]
    public void CancelledSetupCannotReleaseItsKey()
    {
        using var setup = PendingVaultSetup.Begin(Guid.NewGuid());
        var code = setup.GetRecoveryCode();
        setup.Dispose();
        Assert.ThrowsExactly<InvalidOperationException>(() => setup.ConfirmSaved(code));
    }
}
