using SIContentService.Helpers;

namespace SIContentService.UnitTests.Helpers;

internal sealed class FileSystemErrorsTests
{
    [Test]
    [Platform(Include = "Linux")]
    public void IsDiskFull_RecognizesOperatingSystemError()
    {
        var exception = Assert.Throws<IOException>(() => File.WriteAllText("/dev/full", "test"))!;
        Assert.That(FileSystemErrors.IsDiskFull(exception), Is.True);
    }

    [Test]
    public void IsDiskFull_DoesNotMatchOtherIoErrors()
    {
        Assert.That(FileSystemErrors.IsDiskFull(new IOException("Another I/O error")), Is.False);
    }

    [Test]
    [Platform(Include = "Linux")]
    public void IsDiskFull_RecognizesQuotaExhaustion()
    {
        Assert.That(FileSystemErrors.IsDiskFull(new QuotaException()), Is.True);
    }

    private sealed class QuotaException : IOException
    {
        public QuotaException() => HResult = unchecked((int)0x80070000) | 122;
    }
}
