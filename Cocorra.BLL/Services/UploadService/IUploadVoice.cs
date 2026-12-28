using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Cocorra.BLL.Services.Upload
{
    public interface IUploadVoice
    {
        /// <summary>
        /// Returns the bare object key ("Uploads/Voices/&lt;guid&gt;.ext"), never a URL: voice
        /// recordings are private and read through presigned URLs. "Error:..." on failure.
        /// </summary>
        Task<string> SaveVoice (IFormFile voiceFile);

        /// <summary>
        /// Deletes a voice recording by bare object key or legacy full URL. Never throws; logs
        /// structured errors when deletion fails or an absolute URL cannot be mapped to a key.
        /// </summary>
        Task DeleteVoiceAsync(string? voicePath, Guid? userId, string reason);
    }
}