using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace Cocorra.BLL.Base
{
    public class Response<T>
    {
        public HttpStatusCode StatusCode { get; set; }
        public object? Meta { get; set; }

        public bool Succeeded { get; set; }
        public string? Message { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ErrorCode { get; set; }
        public List<string>? Errors { get; set; }
        public T? Data { get; set; }

        public Response<T> WithErrorCode(string errorCode)
        {
            ErrorCode = errorCode;
            return this;
        }
        public Response()
        {

        }
        public Response(T data, string message = "", bool succeeded = true)
        {
            Data = data;
            Message = message;
            Succeeded = succeeded;
        }
        public Response(string message)
        {
            Succeeded = false;
            Message = message;
        }
        public Response(string message, bool succeeded)
        {
            Succeeded = succeeded;
            Message = message;
        }



    }
}