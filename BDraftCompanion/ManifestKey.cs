namespace BDraftCompanion;

/// <summary>원격 자료 목록(manifest.json) 서명을 확인하는 공개 키 — ECDSA P-256, SubjectPublicKeyInfo DER.
/// 비밀 키는 운영자 데스크탑에만 있다(publish.py). 바꾸면 이전 앱은 새 묶음을 받지 않는다.</summary>
internal static class ManifestKey
{
    public const string SpkiBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEj/l7dxGxgsTL/bBu0LJo3t5ZGZTiuS7414OuT3EjHJCwRYm1wVD5tqkDdi0PXP0vFBMomEwHto0F6dd3lUkr9Q==";
}
