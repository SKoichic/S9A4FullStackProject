using System.Security.Cryptography;

internal sealed partial class SoloTransfer
{
    // 比较已取锁的本机快照和通过完整校验的候选。缺失文件、空文件有不同语义。
    private static bool MatchLocalIdentityAndCheckDuplicate(Snapshot current, Snapshot incoming)
    {
        if (current.Files[1] is not byte[] left || incoming.Files[1] is not byte[] right) return false;

        // 同一身份每次导入时重新由本机保护，封装后的字节不同也是正常情况。
        // 外机直接拷来的身份可能不可读，此时仍须允许合法换机，保留原组后再替换。
        SoloProfile? old = null, fresh = null;
        byte[]? first = null, second = null;
        try
        {
            old = SoloProfile.ReadTransferIdentity(left, fromLocal: true);
            fresh = SoloProfile.ReadTransferIdentity(right, fromLocal: true);
            first = old.CopyTransferIdentity();
            second = fresh.CopyTransferIdentity();
            if (!CryptographicOperations.FixedTimeEquals(first, second)) return false;

            // 同一身份且主档相同时，切换附档不应仅因重新保护产生了不同密文就丢失
            // 原本匹配的离线修改回执。原字节已在当前用户下完整解开并与来档核对。
            if (current.Files[0] is not byte[] main || !main.AsSpan().SequenceEqual(incoming.Files[0]))
                return false;
            incoming.Files[1] = left.ToArray();
            for (int i = 2; i < Names.Length; ++i)
            {
                byte[]? a = current.Files[i], b = incoming.Files[i];
                if (a == null ? b != null : b == null || !a.AsSpan().SequenceEqual(b)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException)
        {
            return false;
        }
        finally
        {
            old?.Clear();
            fresh?.Clear();
            if (first != null) CryptographicOperations.ZeroMemory(first);
            if (second != null) CryptographicOperations.ZeroMemory(second);
        }
    }
}
