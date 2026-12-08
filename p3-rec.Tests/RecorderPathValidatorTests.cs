using System.Runtime.InteropServices;
using p3_rec;
using Xunit;

namespace p3_rec.Tests;

public sealed class RecorderPathValidatorTests
{
    [Theory]
    [InlineData("/home2/samba/recordings/session.ts", "session.ts")]
    [InlineData("/home2/samba/recordings/file..with..dots.ts", "file..with..dots.ts")]
    public void Validate_LinuxValidPaths_ReturnsPath(string path, string filename)
    {
        var paths = new SmsRecordingPaths(Windows: null, Linux: path);
        string result = RecorderPathValidator.Validate(paths, OSPlatform.Linux, RecorderOptions.Default, filename);
        Assert.Equal(path, result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/tmp/evil.ts")]
    [InlineData("/home2/samba/")]
    [InlineData("/home2/samba/../etc/passwd.ts")]
    [InlineData("/home2/samba/dir/./file.ts")]
    [InlineData("/home2/samba/dir//file.ts")]
    [InlineData("/home2/samba/dir\\file.ts")]
    [InlineData("/home2/samba/dir/file.ts\0")]
    [InlineData("/home2/samba/dir/file.sh")]
    [InlineData("/home2/samba_evil/file.ts")]
    public void Validate_LinuxInvalidPaths_Throws(string? path)
    {
        var paths = new SmsRecordingPaths(Windows: null, Linux: path);
        Assert.Throws<RecordingPathRejectedException>(
            () => RecorderPathValidator.Validate(paths, OSPlatform.Linux, RecorderOptions.Default));
    }

    [Theory]
    [InlineData(@"\\nonus\teachers\recordings\session.ts", "session.ts")]
    [InlineData(@"\\NONUS\TEACHERS\recordings\file..ts", "file..ts")]
    public void Validate_WindowsValidPaths_ReturnsPath(string path, string filename)
    {
        var paths = new SmsRecordingPaths(Windows: path, Linux: null);
        string result = RecorderPathValidator.Validate(paths, OSPlatform.Windows, RecorderOptions.Default, filename);
        Assert.Equal(path, result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"C:\Windows\temp\evil.ts")]
    [InlineData(@"\\nonus\teachers\")]
    [InlineData(@"\\nonus\teachers\..\secret\file.ts")]
    [InlineData(@"\\nonus\teachers\dir/file.ts")]
    [InlineData(@"\\nonus\teachers\dir\file.ts:ads")]
    [InlineData(@"\\nonus\teachers\dir\file.exe")]
    [InlineData(@"\\nonus\teachers\dir.\file.ts")]
    [InlineData(@"\\nonus\teachers\dir\file.ts.")]
    [InlineData(@"\\nonus\teachers\dir\CON.ts")]
    [InlineData(@"\\nonus\teachers\dir\nul.ts")]
    [InlineData(@"\\nonus\teachers\dir\COM1.ts")]
    [InlineData(@"\\nonus\teachers\dir\bad*name.ts")]
    [InlineData(@"\\nonus\teachers\dir\bad?name.ts")]
    [InlineData(@"\\nonus\teachers\dir\bad<name>.ts")]
    [InlineData(@"\\nonus\teachers_evil\file.ts")]
    public void Validate_WindowsInvalidPaths_Throws(string? path)
    {
        var paths = new SmsRecordingPaths(Windows: path, Linux: null);
        Assert.Throws<RecordingPathRejectedException>(
            () => RecorderPathValidator.Validate(paths, OSPlatform.Windows, RecorderOptions.Default));
    }

    [Fact]
    public void Validate_FilenameMismatch_ThrowsInvalidOperation()
    {
        var paths = new SmsRecordingPaths(Windows: null, Linux: "/home2/samba/recordings/actual.ts");
        Assert.Throws<RecordingPathRejectedException>(
            () => RecorderPathValidator.Validate(paths, OSPlatform.Linux, RecorderOptions.Default, "different.ts"));
    }

    [Fact]
    public void Validate_CustomPrefixWithoutTrailingSlash_RejectsSiblingDirectory()
    {
        var options = RecorderOptions.Default with { AllowedLinuxPrefix = "/custom/share" };
        var sibling = new SmsRecordingPaths(Windows: null, Linux: "/custom/share_evil/test.ts");
        var valid = new SmsRecordingPaths(Windows: null, Linux: "/custom/share/test.ts");

        Assert.Throws<RecordingPathRejectedException>(
            () => RecorderPathValidator.Validate(sibling, OSPlatform.Linux, options));
        Assert.Equal("/custom/share/test.ts", RecorderPathValidator.Validate(valid, OSPlatform.Linux, options));
    }

    [Fact]
    public void Validate_UnsupportedPlatform_IsRejected()
    {
        var paths = new SmsRecordingPaths(Windows: @"\\nonus\teachers\a.ts", Linux: "/home2/samba/a.ts");
        Assert.Throws<RecordingPathRejectedException>(
            () => RecorderPathValidator.Validate(paths, OSPlatform.OSX, RecorderOptions.Default));
    }
}
