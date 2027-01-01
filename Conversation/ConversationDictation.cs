using System;
using System.Speech.Recognition;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        // The conversation UI runs on one dispatcher. Only one pane may own the microphone.
        private static ConversationDocument _dictationOwner;
        private SpeechRecognitionEngine _dictation;
        private bool _dictationStopping;

        private void StartDictation()
        {
            if (_dictation != null)
            {
                Post("dictationStatus", new { state = _dictationStopping ? "stopping" : "listening", message = "Microphone in use." });
                return;
            }

            if (!Visible || _dictationOwner != null)
            {
                Post("dictationStatus", new { state = "idle", message = "The microphone is in use in another conversation or this pane is hidden." });
                return;
            }

            try
            {
                _dictation = new SpeechRecognitionEngine();
                _dictationOwner = this;
                _dictation.SpeechRecognized += OnSpeechRecognized;
                _dictation.RecognizeCompleted += OnDictationCompleted;
                _dictation.LoadGrammar(new DictationGrammar());
                _dictation.SetInputToDefaultAudioDevice();
                _dictation.RecognizeAsync(RecognizeMode.Multiple);
                Post("dictationStatus", new { state = "listening", message = "Listening. Select Stop mic when finished." });
            }
            catch (Exception error)
            {
                ReleaseDictation();
                Post("dictationStatus", new { state = "idle", message = "Could not start local dictation. " + error.Message });
            }
        }

        private void StopDictation()
        {
            if (_dictation == null)
            {
                Post("dictationStatus", new { state = "idle", message = "" });
                return;
            }
            if (_dictationStopping) return;

            _dictationStopping = true;
            try { _dictation.RecognizeAsyncStop(); }
            catch (InvalidOperationException) { ReleaseDictation(notify: true); }
        }

        private void OnSpeechRecognized(object sender, SpeechRecognizedEventArgs args)
        {
            string text = args.Result?.Text;
            OnUi(() =>
            {
                if (ReferenceEquals(_dictation, sender) && !string.IsNullOrWhiteSpace(text))
                    Post("dictationText", new { text });
            });
        }

        private void OnDictationCompleted(object sender, RecognizeCompletedEventArgs args) => OnUi(() =>
        {
            if (!ReferenceEquals(_dictation, sender)) return;
            ReleaseDictation();
            Post("dictationStatus", new { state = "idle", message = args.Error == null ? "" : "Dictation stopped. " + args.Error.Message });
        });

        // Closing or hiding a pane cancels any unfinished phrase and releases its audio input.
        private void ReleaseDictation(bool notify = false)
        {
            var engine = _dictation;
            if (engine == null) return;

            _dictation = null;
            _dictationStopping = false;
            _dictationOwner = null;
            engine.SpeechRecognized -= OnSpeechRecognized;
            engine.RecognizeCompleted -= OnDictationCompleted;
            try { engine.RecognizeAsyncCancel(); }
            catch (InvalidOperationException) { }
            finally { engine.Dispose(); }

            if (notify) Post("dictationStatus", new { state = "idle", message = "" });
        }
    }
}
