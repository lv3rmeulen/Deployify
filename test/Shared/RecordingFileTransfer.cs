using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.FileTransfer;

namespace Deployify.Tests.Shared;

/// <summary>An upload that only records what it was asked to put where.</summary>
internal sealed class RecordingFileTransfer : IFileTransfer
{
    public List<(string LocalFile, string RemotePath)> Uploads { get; } = [];

    public string Describe => "a test upload";

    public Task<string?> UnavailableReasonAsync(CancellationToken ct) => Task.FromResult<string?>(null);

    public Task<IReadOnlyList<string>> CheckAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);

    public Task UploadAsync(string localFile, string remotePath, CancellationToken ct)
    {
        if (!File.Exists(localFile))
        {
            throw new FileNotFoundException("The file to upload doesn't exist.", localFile);
        }

        Uploads.Add((localFile, remotePath));
        return Task.CompletedTask;
    }
}
