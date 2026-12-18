using System.Diagnostics;
using System.Text;

namespace RtspRecServer.Server.Services;

internal static class MediaInfoReader
{
    public static async Task<string> ReadAsync(string filePath)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "mediainfo",
                Arguments = $"\"{filePath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = new Process { StartInfo = startInfo };
            process.Start();
            var outputTask = ReadStreamAsync(process.StandardOutput.BaseStream);
            var errorTask = ReadStreamAsync(process.StandardError.BaseStream);
            await Task.WhenAll(outputTask, errorTask);
            await process.WaitForExitAsync();

            var output = DecodeOutput(outputTask.Result);
            var error = DecodeOutput(errorTask.Result);
            var raw = string.IsNullOrWhiteSpace(output) ? error : output;
            return raw.Replace("\r\n", "\n").Replace("\r", "\n");
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static async Task<byte[]> ReadStreamAsync(Stream stream)
    {
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        return memory.ToArray();
    }

    private static string DecodeOutput(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            var utf8 = new UTF8Encoding(false, true);
            return utf8.GetString(bytes);
        }
        catch
        {
            return Encoding.GetEncoding("GB18030").GetString(bytes);
        }
    }
}
