
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SimplePS5PatchDownloader;

public class MainForm : Form
{
    readonly TextBox urlBox = new()
    {
        Dock = DockStyle.Top,
        PlaceholderText = "Paste Sony PS5 _sc.pkg or .json URL"
    };

    readonly TextBox outBox = new()
    {
        Dock = DockStyle.Top,
        PlaceholderText = "Output folder"
    };

    readonly Button browseBtn = new() { Text = "Choose Folder", Dock = DockStyle.Top, Height = 34 };
    readonly Button startBtn = new() { Text = "Download Update", Dock = DockStyle.Top, Height = 42 };

    readonly CheckBox sslCompat = new()
    {
        Text = "Compatibility mode for Sony CDN SSL errors",
        Dock = DockStyle.Top,
        Height = 30,
        Checked = false
    };

    readonly ProgressBar progress = new() { Dock = DockStyle.Top, Height = 24 };
    readonly Label status = new() { Dock = DockStyle.Top, Height = 48, Text = "Ready." };

    public MainForm()
    {
        Text = "Simple PS5 Patch Downloader v2";
        Width = 760;
        Height = 285;
        StartPosition = FormStartPosition.CenterScreen;

        Controls.Add(status);
        Controls.Add(progress);
        Controls.Add(startBtn);
        Controls.Add(sslCompat);
        Controls.Add(browseBtn);
        Controls.Add(outBox);
        Controls.Add(urlBox);

        browseBtn.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog();
            if (dialog.ShowDialog() == DialogResult.OK)
                outBox.Text = dialog.SelectedPath;
        };

        startBtn.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(urlBox.Text) || string.IsNullOrWhiteSpace(outBox.Text))
            {
                MessageBox.Show("Paste the Sony URL and choose an output folder.");
                return;
            }

            startBtn.Enabled = false;
            try
            {
                await DownloadAsync(urlBox.Text.Trim(), outBox.Text.Trim(), sslCompat.Checked, CancellationToken.None);
                MessageBox.Show("Finished. The merged PKG is ready.", "Done");
            }
            catch (Exception ex)
            {
                var baseEx = ex.GetBaseException();
                MessageBox.Show(
                    $"{ex.Message}\r\n\r\nDetails:\r\n{baseEx.GetType().Name}: {baseEx.Message}",
                    "Download error");
            }
            finally
            {
                startBtn.Enabled = true;
            }
        };
    }

    static string ToManifestUrl(string input)
    {
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri))
            throw new Exception("That is not a valid URL.");

        if (!uri.Host.EndsWith("playstation.net", StringComparison.OrdinalIgnoreCase))
            throw new Exception("For safety, this tool only accepts playstation.net download URLs.");

        if (input.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return input;

        if (input.EndsWith("_sc.pkg", StringComparison.OrdinalIgnoreCase))
            return input[..^7] + ".json";

        throw new Exception("Use the Sony PS5 _sc.pkg link from /app/info/.../ or its .json manifest.");
    }

    static HttpClient CreateClient(bool sslCompatibility)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            SslProtocols = SslProtocols.Tls12
        };

        // Some Sony CDN connections fail certificate validation on certain
        // Windows/network configurations. This is intentionally opt-in and
        // restricted by ToManifestUrl()/piece host checks to playstation.net.
        if (sslCompatibility)
            handler.ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(60)
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return client;
    }

    async Task DownloadAsync(string inputUrl, string outputFolder, bool sslCompatibility, CancellationToken ct)
    {
        Directory.CreateDirectory(outputFolder);
        string manifestUrl = ToManifestUrl(inputUrl);

        using var client = CreateClient(sslCompatibility);

        status.Text = "Reading Sony manifest...";
        using var manifestReq = new HttpRequestMessage(HttpMethod.Get, manifestUrl)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };

        using var manifestResp = await client.SendAsync(manifestReq, HttpCompletionOption.ResponseHeadersRead, ct);
        manifestResp.EnsureSuccessStatusCode();
        string manifestText = await manifestResp.Content.ReadAsStringAsync(ct);

        using var doc = JsonDocument.Parse(manifestText);
        var root = doc.RootElement;

        if (!root.TryGetProperty("pieces", out var piecesEl) || piecesEl.ValueKind != JsonValueKind.Array)
            throw new Exception("The Sony JSON did not contain a valid 'pieces' array.");

        long finalSize = GetLong(root, "originalFileSize", "fileSize", "size");
        var pieces = new List<Piece>();

        foreach (var p in piecesEl.EnumerateArray())
        {
            string pieceUrl = GetString(p, "url", "pieceUrl");
            if (string.IsNullOrWhiteSpace(pieceUrl))
                throw new Exception("A manifest piece is missing its URL.");

            if (!Uri.TryCreate(pieceUrl, UriKind.Absolute, out var pu) ||
                !pu.Host.EndsWith("playstation.net", StringComparison.OrdinalIgnoreCase))
                throw new Exception("A manifest piece points outside playstation.net; download stopped.");

            pieces.Add(new Piece
            {
                Url = pieceUrl,
                Offset = GetLong(p, "fileOffset", "offset"),
                Size = GetLong(p, "fileSize", "size"),
                HashValue = GetStringOptional(p, "hashValue", "sha1", "sha256", "sha1Hash", "sha256Hash")
            });
        }

        pieces = pieces.OrderBy(p => p.Offset).ToList();
        if (pieces.Count == 0)
            throw new Exception("The manifest contained no package pieces.");

        if (finalSize <= 0)
            finalSize = pieces.Max(p => p.Offset + p.Size);

        string contentId = Path.GetFileNameWithoutExtension(new Uri(manifestUrl).AbsolutePath);
        string outputPath = Path.Combine(outputFolder, contentId + ".pkg");

        await using var fs = new FileStream(
            outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read,
            bufferSize: 1024 * 1024, useAsync: true);

        fs.SetLength(finalSize);

        long downloadedTotal = 0;
        byte[] buffer = new byte[4 * 1024 * 1024];

        for (int i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            status.Text = $"Downloading piece {i + 1}/{pieces.Count}...";

            using var req = new HttpRequestMessage(HttpMethod.Get, piece.Url)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            await using var network = await resp.Content.ReadAsStreamAsync(ct);

            using var sha1 = SHA1.Create();
            using var sha256 = SHA256.Create();

            fs.Position = piece.Offset;
            long pieceWritten = 0;

            while (true)
            {
                int read = await network.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                if (read == 0) break;

                await fs.WriteAsync(buffer.AsMemory(0, read), ct);

                sha1.TransformBlock(buffer, 0, read, null, 0);
                sha256.TransformBlock(buffer, 0, read, null, 0);

                pieceWritten += read;
                downloadedTotal += read;

                int pct = (int)Math.Clamp(downloadedTotal * 100L / Math.Max(1, finalSize), 0, 100);
                progress.Value = pct;
                status.Text = $"Piece {i + 1}/{pieces.Count} — {pct}%";
            }

            sha1.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

            if (piece.Size > 0 && pieceWritten != piece.Size)
                throw new Exception($"Piece {i + 1} size mismatch. Expected {piece.Size}, got {pieceWritten}.");

            if (!string.IsNullOrWhiteSpace(piece.HashValue))
            {
                string expected = NormalizeHash(piece.HashValue!);
                string h1 = Convert.ToHexString(sha1.Hash!).ToLowerInvariant();
                string h256 = Convert.ToHexString(sha256.Hash!).ToLowerInvariant();

                if (!expected.Equals(h1, StringComparison.OrdinalIgnoreCase) &&
                    !expected.Equals(h256, StringComparison.OrdinalIgnoreCase))
                    throw new Exception($"Piece {i + 1} hash verification failed.");
            }
        }

        await fs.FlushAsync(ct);
        progress.Value = 100;
        status.Text = $"Done: {outputPath}";
    }

    static string NormalizeHash(string value) =>
        value.Replace(":", "").Replace("-", "").Trim().ToLowerInvariant();

    static string GetString(JsonElement e, params string[] names)
    {
        foreach (string n in names)
            if (e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString() ?? "";
        return "";
    }

    static string? GetStringOptional(JsonElement e, params string[] names)
    {
        string s = GetString(e, names);
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    static long GetLong(JsonElement e, params string[] names)
    {
        foreach (string n in names)
        {
            if (!e.TryGetProperty(n, out var v)) continue;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long x)) return x;
            if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out long y)) return y;
        }
        return 0;
    }

    sealed class Piece
    {
        public string Url { get; set; } = "";
        public long Offset { get; set; }
        public long Size { get; set; }
        public string? HashValue { get; set; }
    }
}

internal static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}
