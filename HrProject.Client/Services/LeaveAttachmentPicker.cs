using HrProject.Shared.Models;
using Microsoft.AspNetCore.Components.Forms;

namespace HrProject.Client.Services;

internal static class LeaveAttachmentPicker
{
    internal static async Task AddSelectedAsync(
        InputFileChangeEventArgs eventArgs,
        List<LeaveAttachmentUploadDto> target,
        Action<string?> setError)
    {
        setError(null);
        var remaining = 10 - target.Count;
        if (remaining <= 0)
        {
            setError("แนบไฟล์ได้ไม่เกิน 10 ไฟล์ต่อครั้ง");
            return;
        }

        IReadOnlyList<IBrowserFile> files;
        try
        {
            files = eventArgs.GetMultipleFiles(remaining);
        }
        catch (InvalidOperationException)
        {
            setError($"เลือกไฟล์ได้อีกไม่เกิน {remaining} ไฟล์");
            return;
        }

        const long maxFileSize = 10 * 1024 * 1024;
        foreach (var file in files)
        {
            var extension = Path.GetExtension(file.Name).ToLowerInvariant();
            if (extension is not (".pdf" or ".jpg" or ".jpeg" or ".png"))
            {
                setError($"ไฟล์ {file.Name} ไม่รองรับ รองรับเฉพาะ PDF, JPG และ PNG");
                return;
            }
            if (file.Size == 0 || file.Size > maxFileSize)
            {
                setError($"ไฟล์ {file.Name} ต้องมีขนาดมากกว่า 0 และไม่เกิน 10 MB");
                return;
            }

            await using var stream = file.OpenReadStream(maxFileSize);
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            target.Add(new LeaveAttachmentUploadDto(
                Path.GetFileName(file.Name),
                string.IsNullOrWhiteSpace(file.ContentType)
                    ? "application/octet-stream"
                    : file.ContentType,
                memory.ToArray()));
        }
    }
}

