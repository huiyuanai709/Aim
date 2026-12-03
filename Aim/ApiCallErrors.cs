namespace Aim;

internal static class ApiCallErrors
{
    public static string Format(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ApiResponseException api)
                return api.Message;
        }

        return exception.Message;
    }
}
