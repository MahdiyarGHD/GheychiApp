using Android.Content;
using Android.Speech;

namespace Gheychi.App.Platforms.Android;

/// <summary>System speech-to-text; the recognized draft is never sent automatically.</summary>
internal static class SamsungDictation
{
    public const int RequestCode = 7304;
    private static TaskCompletionSource<string?>? _pending;

    public static async Task<string?> RequestAsync(string prompt)
    {
        if (_pending is not null || Platform.CurrentActivity is not { } activity) return null;
        var completion = _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var intent = new Intent(RecognizerIntent.ActionRecognizeSpeech);
            intent.PutExtra(RecognizerIntent.ExtraLanguageModel, RecognizerIntent.LanguageModelFreeForm);
            intent.PutExtra(RecognizerIntent.ExtraPrompt, prompt);
            intent.PutExtra(RecognizerIntent.ExtraLanguage, System.Globalization.CultureInfo.CurrentUICulture.Name);
            activity.StartActivityForResult(intent, RequestCode);
            return await completion.Task.WaitAsync(TimeSpan.FromMinutes(2));
        }
        finally { _pending = null; }
    }

    public static void Complete(string? text) => _pending?.TrySetResult(text);
}
