using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace LocalFurtherCtrl;

internal static class WindowsUpdate
{
    // Public key only. A server checksum alone cannot authorize replacing an elevated app.
    private const string PublicKey = "MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEA02etqfBPO8DQ9vaTZz9qiv38COxSd7Si1cGm0CZsBIMCyAOFouHZ4PGu/H0B6C14Ub5yGy0X8NoDNKCKqK4As+BK0oJAAxYqQqNDTBcW5G7x6uEd0Up18cPeXi/SkXh6ENYE5gh0cnS9vsNs2/qTL+PLLnWGOnznMSfe20vFni7EtP2la6LHBLim6OdlH50qTLQYIpokJ1T0DGskXKQ9gstN8Pacrakndd1XGjWnjEYn0LUUKS79X/ftK+j5whRAogh0ctaiuXB/S2T7Ia0kIrVUul9k9su5fT2B8Qr14aFBks4lHNxc8Ue+/yFzLVMye+oTycq7MIdn/2GUNw5lb5HrGR1mXt7+iqCJuDQ9908gf3KmqayNW8xtM0IJwbgrtBaRqYzHkIDkC+YFgROaKhrqqZ/+B93ZslhGsjn672bKQLoEbD1vUU26sxaSJhbqSPB2Dk00uKlAKSipLNBQokY99RC6udkoIWOuMGPPtBY/HtqImnLiRhHfADFtlt9PAgMBAAE=";

    internal static void Verify(string path, string version)
    {
        using var stream = File.OpenRead(path);
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey),out _);
        int length = rsa.KeySize / 8;
        long remaining = stream.Length - length - 8;
        if (remaining <= 0) throw new InvalidDataException("更新包不完整。");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        while (remaining > 0)
        {
            int n = (int)Math.Min(remaining,buffer.Length);
            stream.ReadExactly(buffer,0,n);
            sha.AppendData(buffer,0,n);
            remaining -= n;
        }
        string digest = Convert.ToHexString(sha.GetHashAndReset());
        stream.ReadExactly(buffer,0,length+8);
        if (!buffer.AsSpan(length,8).SequenceEqual("LFCWUP01"u8) ||
            !rsa.VerifyData(Encoding.ASCII.GetBytes($"LocalFurtherCtrl/windows/stable/{version}/{digest}"),
                buffer.AsSpan(0,length),HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1) ||
            FileVersionInfo.GetVersionInfo(path).ProductVersion?.Split('+')[0] != version)
            throw new InvalidDataException("程序签名或版本不符，未安装。");
    }

    internal static void Install(string exe, string package, ShareUpdate.Manifest manifest)
    {
        string folder = Path.GetDirectoryName(exe)!;
        string stage = Path.Combine(folder, $".lfc-{Guid.NewGuid():N}.exe");
        string backup = exe + ".lfc-previous";
        try
        {
            // Stage on the destination volume; never execute the partial download.
            File.Copy(package,stage);
            using var guard = new FileStream(stage, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (guard.Length != manifest.Full.Size ||
                !Convert.ToHexString(SHA256.HashData(guard)).Equals(manifest.Full.Sha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("安装前校验失败。");
            Verify(stage,manifest.Version);
            if (FileVersionInfo.GetVersionInfo(exe).ProductVersion?.Split('+')[0] != ShareUpdate.Current.ToString())
                throw new IOException("另一实例已替换程序，请重新启动。");

            // NTFS allows renaming the running image. Keep one previous version.
            File.Move(exe,backup,true);
            try
            {
                File.Move(stage,exe);
                try
                {
                    using var child = Process.Start(new ProcessStartInfo(exe)
                    {
                        WorkingDirectory = folder, UseShellExecute = false,
                        Arguments = Program.IsAdministrator ? "" : "--normal"
                    }) ?? throw new IOException("无法启动新版。");
                }
                catch { File.Move(exe,stage); throw; }
            }
            catch { File.Move(backup,exe); throw; }
            try { File.Delete(package); } catch (IOException) { }
        }
        finally { File.Delete(stage); }
    }
}
