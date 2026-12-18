using System;
using System.IO;
using System.Net;
using System.Threading;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace DwsImageSync
{
    public sealed class StoredObjectInfo
    {
        public long Length { get; set; }
        public string ETag { get; set; }
    }

    public interface IObjectStore : IDisposable
    {
        /// <summary>Throws when the bucket cannot be listed (wrong key, endpoint or bucket).</summary>
        void CheckAccess(CancellationToken token);

        void Put(string key, string filePath, string contentType, byte[] md5, CancellationToken token);

        /// <summary>Null when the object does not exist.</summary>
        StoredObjectInfo Head(string key, CancellationToken token);
    }

    /// <summary>Viettel Cloud Object Storage through the standard AWS S3 SDK (path-style, SigV4).</summary>
    public sealed class S3ObjectStore : IObjectStore
    {
        private readonly AmazonS3Client client;
        private readonly string bucket;
        private readonly S3CannedACL acl;

        public S3ObjectStore(S3Settings settings, S3Credentials credentials)
        {
            bucket = settings.Bucket;
            acl = string.IsNullOrWhiteSpace(settings.ObjectAcl) ? null : S3CannedACL.FindValue(settings.ObjectAcl);

            var config = new AmazonS3Config
            {
                ServiceURL = settings.ServiceUrl,
                ForcePathStyle = true,
                Timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds),
                ReadWriteTimeout = TimeSpan.FromSeconds(settings.TimeoutSeconds),
                MaxErrorRetry = 2,
                // S3-compatible stores do not all support the newer CRC32 trailing checksums.
                // Content-MD5 is sent explicitly instead (see Put).
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
            };
            if (!string.IsNullOrWhiteSpace(settings.AuthenticationRegion))
                config.AuthenticationRegion = settings.AuthenticationRegion;

            if (ServicePointManager.DefaultConnectionLimit < 16) ServicePointManager.DefaultConnectionLimit = 16;
            client = new AmazonS3Client(new BasicAWSCredentials(credentials.AccessKey, credentials.SecretKey), config);
        }

        public void CheckAccess(CancellationToken token)
        {
            client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, MaxKeys = 1 }, token)
                .GetAwaiter().GetResult();
        }

        public void Put(string key, string filePath, string contentType, byte[] md5, CancellationToken token)
        {
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan))
            {
                var request = new PutObjectRequest
                {
                    BucketName = bucket,
                    Key = key,
                    InputStream = stream,
                    AutoCloseStream = false,
                    ContentType = contentType,
                    MD5Digest = Convert.ToBase64String(md5),
                    UseChunkEncoding = false
                };
                if (acl != null) request.CannedACL = acl;
                client.PutObjectAsync(request, token).GetAwaiter().GetResult();
            }
        }

        public StoredObjectInfo Head(string key, CancellationToken token)
        {
            try
            {
                GetObjectMetadataResponse response = client.GetObjectMetadataAsync(
                    new GetObjectMetadataRequest { BucketName = bucket, Key = key }, token).GetAwaiter().GetResult();
                return new StoredObjectInfo { Length = response.ContentLength, ETag = response.ETag };
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }

        public void Dispose()
        {
            client.Dispose();
        }
    }
}
