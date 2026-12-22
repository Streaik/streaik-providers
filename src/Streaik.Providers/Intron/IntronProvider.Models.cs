namespace Streaik.Providers;

internal sealed partial class IntronProvider
{
    // https://docs.voice.intron.io/docs/stt/supported-languages
    private static readonly (string Code, string Name)[] TranscriptionLanguages =
    [
        ("af", "Afrikaans-English"), ("ak", "Akan-English"), ("am", "Amharic-English"), ("ar", "Arabic"),
        ("bem", "Bemba"), ("bg", "Bulgarian"), ("cs", "Czech"), ("da", "Danish"), ("de", "German"),
        ("el", "Greek"), ("en", "English"), ("es", "Spanish"), ("et", "Estonian"), ("fi", "Finnish"), ("fr", "French"),
        ("ff", "Fulani"), ("fuc", "Fulani (Pulaar)"), ("fuf", "Fulani (Pular)"), ("fub", "Fulani (Adamawa Fulfulde)"),
        ("fuv", "Fulani (Nigerian Fulfulde)"), ("fuq", "Fulani (Central-Eastern Niger Fulfulde)"),
        ("fue", "Fulani (Borgu Fulfulde)"), ("ffm", "Fulani (Maasina Fulfulde)"), ("gaa", "Ga"),
        ("ha", "Hausa-English"), ("hr", "Croatian"), ("hu", "Hungarian"), ("ig", "Igbo-English"), ("it", "Italian"),
        ("lt", "Lithuanian"), ("lv", "Latvian"), ("lg", "Luganda-English"), ("mt", "Maltese"), ("nl", "Dutch"),
        ("nso", "Northern Sotho"), ("nyn", "Nyankole"), ("om", "Oromo"), ("pcm", "Pidgin-English"), ("pl", "Polish"),
        ("pt", "Portuguese"), ("ro", "Romanian"), ("ru", "Russian"), ("rw", "Kinyarwanda-English-French"),
        ("sk", "Slovak"), ("sl", "Slovenian"), ("sn", "Shona"), ("st", "Sotho"), ("sv", "Swedish"),
        ("sw", "Swahili-English"), ("tn", "Tswana"), ("tw", "Twi"), ("uk", "Ukrainian"), ("wo", "Wolof-French"),
        ("xh", "Xhosa"), ("yo", "Yoruba-English"), ("zu", "Zulu-English"), ("luo", "Dholuo (Luo)"),
        ("kr", "Kanuri"), ("ki", "Kikuyu"), ("nup", "Nupe"), ("ti", "Tigrinya")
    ];

    // https://docs.voice.intron.io/docs/tts/supported-languages-and-accents
    private static readonly (string Code, string Accent, string Label)[] SpeechLanguages =
    [
        ("af", "afrikaans", "Afrikaans"), ("am", "amharic", "Amharic"), ("ha", "hausa", "Hausa"), ("ig", "igbo", "Igbo"),
        ("rw", "kinyarwanda", "Kinyarwanda"), ("lg", "luganda", "Luganda"), ("om", "oromo", "Oromo"), ("pcm", "pidgin", "Pidgin"),
        ("sn", "shona", "Shona"), ("sw", "swahili", "Swahili"), ("wo", "wolof", "Wolof"), ("yo", "yoruba", "Yoruba")
    ];
    private static readonly string[] EnglishMixed =
    [
        "yoruba", "igbo", "hausa", "swahili", "luganda", "zulu", "afrikaans", "setswana", "xhosa", "sepedi", "akan",
        "amharic", "arabic", "fulani", "ga", "kinyarwanda", "sesotho", "shona", "twi", "eggon", "urhobo", "siswati",
        "pidgin", "ebira", "nyandang", "isoko", "epie", "bajju", "bekwarra", "idoma", "bette", "benin"
    ];
    private static readonly string[] EnglishFemale = ["igala", "ogoni", "ijaw", "ibibio", "estako", "chichewa", "ogbia", "isindebele"];
    private static readonly string[] EnglishMale = ["kanuri", "nupe", "tiv", "gerawa"];

    private static IEnumerable<(string Code, string Language, string Accent, string Gender)> Voices()
    {
        foreach (var (code, accent, language) in SpeechLanguages)
        {
            yield return (code, language, accent, "female");
            yield return (code, language, accent, "male");
        }
        foreach (var accent in EnglishMixed.Concat(EnglishFemale)) yield return ("en", "English", accent, "female");
        foreach (var accent in EnglishMixed.Concat(EnglishMale)) yield return ("en", "English", accent, "male");
    }
}
