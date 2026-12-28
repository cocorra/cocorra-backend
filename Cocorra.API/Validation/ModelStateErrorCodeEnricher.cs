using System;
using System.Linq;
using Cocorra.BLL.Base;
using Cocorra.DAL.AppMetaData;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Cocorra.API.Validation
{
    public static class ModelStateErrorCodeEnricher
    {
        public static string ResolveErrorCode(ModelStateDictionary modelState)
        {
            var errors = modelState.Values
                .Where(entry => entry.Errors.Count > 0)
                .SelectMany(entry => entry.Errors)
                .ToList();

            if (errors.Count == 0)
                return ErrorCodes.ValidationFailed;

            return errors.All(e => string.Equals(e.ErrorMessage, AgePolicy.RangeErrorMessage, StringComparison.Ordinal))
                ? ErrorCodes.AgeNotAllowed
                : ErrorCodes.ValidationFailed;
        }

        public static IActionResult Apply(
            Func<ActionContext, IActionResult> innerFactory,
            ActionContext context)
        {
            var result = innerFactory(context);
            if (result is ObjectResult { Value: ProblemDetails problemDetails })
            {
                problemDetails.Extensions["errorCode"] = ResolveErrorCode(context.ModelState);
            }

            return result;
        }
    }
}
