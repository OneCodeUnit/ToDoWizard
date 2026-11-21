async function deriveOperationKey(rootKey, salt, info, usage) {
  let material;
  try {
    material = await crypto.subtle.importKey("raw", rootKey, "HKDF", false, ["deriveKey"]);
  } finally {
    rootKey.fill(0);
  }

  return crypto.subtle.deriveKey({ name: "HKDF", hash: "SHA-256", salt, info }, material,
    { name: "AES-GCM", length: 256 }, false, [usage]);
}

export async function sealOperation(rootKey, salt, info, nonce, associatedData, plaintext) {
  try {
    const key = await deriveOperationKey(rootKey, salt, info, "encrypt");
    return new Uint8Array(await crypto.subtle.encrypt(
      { name: "AES-GCM", iv: nonce, additionalData: associatedData, tagLength: 128 }, key, plaintext));
  } finally {
    plaintext.fill(0);
  }
}

export async function openOperation(rootKey, salt, info, nonce, associatedData, ciphertext) {
  const key = await deriveOperationKey(rootKey, salt, info, "decrypt");
  try {
    return new Uint8Array(await crypto.subtle.decrypt(
      { name: "AES-GCM", iv: nonce, additionalData: associatedData, tagLength: 128 }, key, ciphertext));
  } catch (error) {
    if (error.name === "OperationError") return null;
    throw error;
  }
}
