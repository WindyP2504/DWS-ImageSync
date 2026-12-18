using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace DwsImageSync.Tests
{
    internal static class Assert
    {
        public static void True(bool condition, string message)
        {
            if (!condition) throw new Exception("Assertion failed: " + message);
        }

        public static void Equal<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new Exception("Assertion failed: " + message + " (expected '" + expected + "', got '" + actual + "')");
        }
    }

    internal static class Images
    {
        private static readonly Random Random = new Random(42);

        public static void WriteJpeg(string path, int size = 4096, bool truncated = false)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var data = new byte[size];
            Random.NextBytes(data);
            data[0] = 0xFF; data[1] = 0xD8; data[2] = 0xFF; data[3] = 0xE0;
            data[size - 2] = truncated ? (byte)0x12 : (byte)0xFF;
            data[size - 1] = truncated ? (byte)0x34 : (byte)0xD9;
            File.WriteAllBytes(path, data);
        }

        public static void WritePng(string path, bool truncated = false)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var data = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            data.AddRange(new byte[100]);
            if (!truncated) data.AddRange(new byte[] { 0, 0, 0, 0, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 });
            File.WriteAllBytes(path, data.ToArray());
        }
    }

    /// <summary>In-memory S3 used by the end-to-end test.</summary>
    internal sealed class FakeObjectStore : IObjectStore
    {
        public readonly ConcurrentDictionary<string, byte[]> Objects = new ConcurrentDictionary<string, byte[]>();
        public Func<string, bool> FailPut = key => false;
        public Func<string, bool> WrongETag = key => false;
        public int PutCount;

        public void CheckAccess(CancellationToken token) { }

        public void Put(string key, string filePath, string contentType, byte[] md5, CancellationToken token)
        {
            Interlocked.Increment(ref PutCount);
            if (FailPut(key)) throw new IOException("Simulated S3 failure for " + key);
            Objects[key] = File.ReadAllBytes(filePath);
        }

        public StoredObjectInfo Head(string key, CancellationToken token)
        {
            byte[] data;
            if (!Objects.TryGetValue(key, out data)) return null;
            string etag = WrongETag(key)
                ? "\"00000000000000000000000000000000\""
                : "\"" + Uploader.ToHex(System.Security.Cryptography.MD5.Create().ComputeHash(data)) + "\"";
            return new StoredObjectInfo { Length = data.Length, ETag = etag };
        }

        public void Dispose() { }
    }

    internal sealed class RecordingWms : IWmsImageNotifier
    {
        public readonly List<ParcelImagePayload> Sent = new List<ParcelImagePayload>();
        public bool IsEnabled { get { return true; } }
        public void Send(ParcelImagePayload payload) { lock (Sent) Sent.Add(payload); }
    }
}
