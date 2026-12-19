using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DwsImageSync
{
    public sealed class S3Credentials
    {
        public string AccessKey { get; set; }
        public string SecretKey { get; set; }
    }

    /// <summary>
    /// Stores the S3 key pair encrypted with Windows DPAPI (LocalMachine scope), so it
    /// can be read by the Windows Service account on this machine only. The file is
    /// useless when copied to another machine.
    /// </summary>
    public static class SecretStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DwsImageSync.S3.v1");

        public static void Save(string path, S3Credentials credentials)
        {
            if (credentials == null || string.IsNullOrWhiteSpace(credentials.AccessKey) || string.IsNullOrWhiteSpace(credentials.SecretKey))
                throw new ArgumentException("Access key and secret key are required.");
            byte[] clear = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(credentials));
            byte[] protectedBytes = ProtectedData.Protect(clear, Entropy, DataProtectionScope.LocalMachine);
            Array.Clear(clear, 0, clear.Length);

            string directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temp = path + ".tmp";
            File.WriteAllBytes(temp, protectedBytes);
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        /// <summary>Keys from appsettings.json (S3.AccessKey + S3.SecretKey) if set, otherwise the encrypted SecretFile.</summary>
        public static S3Credentials Resolve(AppSettings settings, out string source)
        {
            if (settings.S3.HasKeysInSettings)
            {
                source = "appsettings.json (S3.AccessKey / S3.SecretKey)";
                return new S3Credentials { AccessKey = settings.S3.AccessKey.Trim(), SecretKey = settings.S3.SecretKey.Trim() };
            }
            string path = settings.ResolvePath(settings.S3.SecretFile);
            source = path + " (encrypted)";
            return Load(path);
        }

        public static S3Credentials Load(string path)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("S3 key not found: fill in S3.AccessKey and S3.SecretKey in appsettings.json, or run DwsImageSync.exe set-secret --from-file <SecretKey.txt>", path);
            byte[] clear = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.LocalMachine);
            try
            {
                S3Credentials credentials = JsonConvert.DeserializeObject<S3Credentials>(Encoding.UTF8.GetString(clear));
                if (credentials == null || string.IsNullOrWhiteSpace(credentials.AccessKey) || string.IsNullOrWhiteSpace(credentials.SecretKey))
                    throw new InvalidDataException("S3 secret file is incomplete: " + path);
                return credentials;
            }
            finally
            {
                Array.Clear(clear, 0, clear.Length);
            }
        }

        /// <summary>
        /// Reads the SecretKey.txt downloaded from Viettel IDC:
        /// {"Endpoint":"...","SecretName":"&lt;access key&gt;","SecretKey":"&lt;secret&gt;"}
        /// </summary>
        public static S3Credentials FromViettelFile(string path, out string endpoint)
        {
            JObject json = JObject.Parse(File.ReadAllText(path));
            endpoint = (string)json["Endpoint"];
            var credentials = new S3Credentials
            {
                AccessKey = ((string)json["SecretName"] ?? (string)json["AccessKey"] ?? string.Empty).Trim(),
                SecretKey = ((string)json["SecretKey"] ?? string.Empty).Trim()
            };
            if (credentials.AccessKey.Length == 0 || credentials.SecretKey.Length == 0)
                throw new InvalidDataException("File does not contain SecretName and SecretKey: " + path);
            return credentials;
        }
    }
}
