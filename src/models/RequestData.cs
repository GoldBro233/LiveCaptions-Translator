namespace LiveCaptionsTranslator.models
{
    public class ChatCompletionsRequestData(string model, List<BaseLLMConfig.Message> messages, double temperature)
    {
        public string model { get; set; } = model;
        public List<BaseLLMConfig.Message> messages { get; set; } = messages;
        public double temperature { get; set; } = temperature;
        public bool stream { get; set; } = false;
    }

    public class OllamaRequestData(string model, List<BaseLLMConfig.Message> messages, double temperature)
        : ChatCompletionsRequestData(model, messages, temperature)
    {
        public int keep_alive { get; set; } = 600;
        public bool think { get; set; } = false;
    }
}
