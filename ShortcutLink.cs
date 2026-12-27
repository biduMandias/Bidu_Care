using System.IO;
using System.Text;

namespace BiduCare;

/// <summary>
/// Leitura do destino de um atalho .lnk direto do formato binário
/// Shell Link, sem COM e sem script (menos gatilho de falso positivo).
///
/// Além da estrutura LinkInfo (caminho local), lê também:
/// - o caminho relativo da seção StringData (atalhos sem LinkInfo),
///   resolvido a partir da pasta do próprio atalho;
/// - o bloco de variável de ambiente da seção ExtraData
///   (EnvironmentVariableDataBlock), comum em atalhos de programas
///   instalados por usuário.
/// Atalho cujo destino não dá pra ler com segurança retorna null e
/// não entra na contagem — nunca vira "quebrado" por chute.
/// </summary>
public static class ShortcutLink
{
    public static string? ReadTarget(string linkPath)
    {
        try
        {
            byte[] data = File.ReadAllBytes(linkPath);
            if (data.Length < 76) return null;
            if (BitConverter.ToUInt32(data, 0) != 0x4C) return null; // cabeçalho
            uint flags = BitConverter.ToUInt32(data, 20);            // LinkFlags
            bool unicode = (flags & 0x80) != 0;                      // IsUnicode
            int pos = 76;

            if ((flags & 0x1) != 0) // HasLinkTargetIDList
            {
                if (pos + 2 > data.Length) return null;
                pos += 2 + BitConverter.ToUInt16(data, pos);
                if (pos > data.Length) return null;
            }

            string? linkInfoTarget = null;
            if ((flags & 0x2) != 0) // HasLinkInfo
            {
                if (pos + 28 > data.Length) return null;
                int infoSize = (int)BitConverter.ToUInt32(data, pos);
                int headerSize = (int)BitConverter.ToUInt32(data, pos + 4);
                if (infoSize < 28 || pos + infoSize > data.Length) return null;

                string? ReadAnsi(int offset) => offset > 0 && offset < infoSize
                    ? ReadNullTerminated(data, pos + offset, pos + infoSize, false) : null;
                string? ReadUnicode(int offset) => offset > 0 && offset < infoSize
                    ? ReadNullTerminated(data, pos + offset, pos + infoSize, true) : null;

                string? basePath, suffix;
                if (headerSize >= 0x24 && infoSize >= 36)
                {
                    basePath = ReadUnicode((int)BitConverter.ToUInt32(data, pos + 28))
                               ?? ReadAnsi((int)BitConverter.ToUInt32(data, pos + 16));
                    suffix = ReadUnicode((int)BitConverter.ToUInt32(data, pos + 32))
                             ?? ReadAnsi((int)BitConverter.ToUInt32(data, pos + 24));
                }
                else
                {
                    basePath = ReadAnsi((int)BitConverter.ToUInt32(data, pos + 16));
                    suffix = ReadAnsi((int)BitConverter.ToUInt32(data, pos + 24));
                }
                if (!string.IsNullOrWhiteSpace(basePath))
                {
                    linkInfoTarget = basePath;
                    if (!string.IsNullOrWhiteSpace(suffix) &&
                        !linkInfoTarget.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        linkInfoTarget = Path.Combine(linkInfoTarget, suffix);
                }
                pos += infoSize;
            }

            // StringData, na ordem fixa do formato.
            string? relativePath = null;
            foreach (var (flag, isRelative) in new[]
            {
                (0x4u, false),   // NAME_STRING
                (0x8u, true),    // RELATIVE_PATH
                (0x10u, false),  // WORKING_DIR
                (0x20u, false),  // COMMAND_LINE_ARGUMENTS
                (0x40u, false),  // ICON_LOCATION
            })
            {
                if ((flags & flag) == 0) continue;
                if (pos + 2 > data.Length) return Normalize(linkInfoTarget, linkPath);
                int chars = BitConverter.ToUInt16(data, pos);
                pos += 2;
                int byteCount = unicode ? chars * 2 : chars;
                if (pos + byteCount > data.Length) return Normalize(linkInfoTarget, linkPath);
                if (isRelative)
                {
                    relativePath = unicode
                        ? Encoding.Unicode.GetString(data, pos, byteCount)
                        : Encoding.Default.GetString(data, pos, byteCount);
                }
                pos += byteCount;
            }

            // ExtraData: procura o EnvironmentVariableDataBlock.
            string? envTarget = null;
            while (pos + 8 <= data.Length)
            {
                int blockSize = (int)BitConverter.ToUInt32(data, pos);
                if (blockSize < 8 || pos + blockSize > data.Length) break;
                uint signature = BitConverter.ToUInt32(data, pos + 4);
                if (signature == 0xA0000001 && blockSize >= 0x314)
                {
                    envTarget = ReadNullTerminated(data, pos + 8 + 260, pos + blockSize, true)
                                ?? ReadNullTerminated(data, pos + 8, pos + 8 + 260, false);
                    break;
                }
                pos += blockSize;
            }

            // Preferência: caminho com variável de ambiente (mais atual),
            // depois LinkInfo, depois caminho relativo.
            return Normalize(envTarget, linkPath)
                   ?? Normalize(linkInfoTarget, linkPath)
                   ?? Normalize(relativePath, linkPath);
        }
        catch { return null; }
    }

    private static string? Normalize(string? target, string linkPath)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        target = Environment.ExpandEnvironmentVariables(target.Trim().Trim('"'));
        if (target.StartsWith("::", StringComparison.Ordinal)) return null; // objeto do shell
        // Destino absoluto do Windows (unidade ou UNC): devolve como está.
        bool windowsAbsolute = target.Length >= 3 &&
            ((char.IsLetter(target[0]) && target[1] == ':' &&
              (target[2] == '\\' || target[2] == '/')) ||
             target.StartsWith(@"\\", StringComparison.Ordinal));
        if (windowsAbsolute) return target;
        if (target.StartsWith("\\", StringComparison.Ordinal)) return null; // relativo à unidade
        try
        {
            if (!Path.IsPathRooted(target))
            {
                string? linkDir = Path.GetDirectoryName(Path.GetFullPath(linkPath));
                if (string.IsNullOrEmpty(linkDir)) return null;
                target = Path.GetFullPath(Path.Combine(linkDir, target));
            }
            else
            {
                target = Path.GetFullPath(target);
            }
        }
        catch { return null; }
        return Path.IsPathRooted(target) ? target : null;
    }

    private static string? ReadNullTerminated(byte[] data, int start, int end, bool unicode)
    {
        try
        {
            if (start < 0 || start >= end || end > data.Length) return null;
            if (unicode)
            {
                int i = start;
                while (i + 1 < end && (data[i] != 0 || data[i + 1] != 0)) i += 2;
                string s = Encoding.Unicode.GetString(data, start, i - start);
                return string.IsNullOrWhiteSpace(s) ? null : s;
            }
            int j = start;
            while (j < end && data[j] != 0) j++;
            string a = Encoding.Default.GetString(data, start, j - start);
            return string.IsNullOrWhiteSpace(a) ? null : a;
        }
        catch { return null; }
    }
}
