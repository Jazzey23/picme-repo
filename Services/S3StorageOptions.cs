namespace Picme.Services;

public sealed record S3StorageOptions(
    string Endpoint,
    string BucketName,
    string AccessKeyId,
    string SecretAccessKey,
    string Region,
    bool ForcePathStyle)
{
    public static S3StorageOptions? TryFromConfiguration(IConfiguration configuration)
    {
        var endpoint = FirstNonEmpty(
            configuration["Storage:S3:Endpoint"],
            configuration["AWS_ENDPOINT_URL"],
            configuration["AWS_S3_ENDPOINT_URL"],
            configuration["S3_ENDPOINT"],
            configuration["ENDPOINT"]);

        var bucketName = FirstNonEmpty(
            configuration["Storage:S3:BucketName"],
            configuration["AWS_S3_BUCKET_NAME"],
            configuration["BUCKET"],
            configuration["S3_BUCKET"]);

        var accessKeyId = FirstNonEmpty(
            configuration["Storage:S3:AccessKeyId"],
            configuration["AWS_ACCESS_KEY_ID"],
            configuration["ACCESS_KEY_ID"]);

        var secretAccessKey = FirstNonEmpty(
            configuration["Storage:S3:SecretAccessKey"],
            configuration["AWS_SECRET_ACCESS_KEY"],
            configuration["SECRET_ACCESS_KEY"]);

        var region = FirstNonEmpty(
            configuration["Storage:S3:Region"],
            configuration["AWS_DEFAULT_REGION"],
            configuration["AWS_REGION"],
            configuration["REGION"]) ?? "auto";

        var forcePathStyleRaw = FirstNonEmpty(
            configuration["Storage:S3:ForcePathStyle"],
            configuration["S3_FORCE_PATH_STYLE"]);
        var forcePathStyle = bool.TryParse(forcePathStyleRaw, out var parsed) && parsed;

        var setCount = 0;
        if (endpoint is not null) setCount++;
        if (bucketName is not null) setCount++;
        if (accessKeyId is not null) setCount++;
        if (secretAccessKey is not null) setCount++;

        if (setCount == 0)
            return null;

        if (setCount < 4)
        {
            var missing = new List<string>();
            if (endpoint is null) missing.Add("AWS_ENDPOINT_URL / Storage:S3:Endpoint");
            if (bucketName is null) missing.Add("AWS_S3_BUCKET_NAME or BUCKET / Storage:S3:BucketName");
            if (accessKeyId is null) missing.Add("AWS_ACCESS_KEY_ID / Storage:S3:AccessKeyId");
            if (secretAccessKey is null) missing.Add("AWS_SECRET_ACCESS_KEY / Storage:S3:SecretAccessKey");

            throw new InvalidOperationException(
                $"Incomplete S3 storage configuration. Missing required values: {string.Join(", ", missing)}.");
        }

        return new S3StorageOptions(
            endpoint!,
            bucketName!,
            accessKeyId!,
            secretAccessKey!,
            region,
            forcePathStyle);
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
                return candidate.Trim();
        }
        return null;
    }
}
