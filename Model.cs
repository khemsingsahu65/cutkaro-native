using System.Collections.Generic;

namespace CutKaroNative
{
    /// <summary>Timeline par ek tukda (clip): source file ka In..Out hissa + uske effects (Export/Preview me lagte hain).</summary>
    public class EditClip
    {
        public string Path;
        public string Name;
        public double Src;          // poori file ki length (seconds)
        public double In;           // source me kahan se
        public double Out;          // source me kahan tak

        public double Speed = 1.0;  // 0.25 .. 4
        public double Vol = 1.0;    // 0 .. 2
        public bool Mute;
        public int Look;            // 0 = normal, 1..12 = Tables.LookNames
        public double LookK = 1.0;  // look ki taakat 0.1 .. 1
        public double Zoom = 1.0;   // 1 .. 2.5
        public int Rot;             // 0, 90, 180, 270
        public bool Flip;
        public int Mask;            // 0 = nahi, 1 = gol (circle)
        public int Trans;           // pichle clip se is clip tak ka transition (Tables.TransNames)
        public double FadeIn;       // clip ke shuru me dheere aana (seconds)
        public double FadeOut;      // clip ke ant me dheere jana (seconds)
        public string Lut;          // .cube LUT file (cinematic rang), khali = nahi

        public double Len { get { return Out - In; } }

        public EditClip Clone()
        {
            return (EditClip)MemberwiseClone();
        }
    }

    /// <summary>Video par likha hua naam / title.</summary>
    public class TitleItem
    {
        public string Text;
        public double Start;   // timeline ka samay (seconds)
        public double Dur;     // kitni der dikhe
        public int Style;      // Tables.TitleStyleNames

        public TitleItem Clone()
        {
            return (TitleItem)MemberwiseClone();
        }
    }

    public class ClipDto
    {
        public string Path { get; set; }
        public double Src { get; set; }
        public double In { get; set; }
        public double Out { get; set; }
        public double Speed { get; set; } = 1.0;
        public double Vol { get; set; } = 1.0;
        public bool Mute { get; set; }
        public int Look { get; set; }
        public double LookK { get; set; } = 1.0;
        public double Zoom { get; set; } = 1.0;
        public int Rot { get; set; }
        public bool Flip { get; set; }
        public int Mask { get; set; }
        public int Trans { get; set; }
        public double FadeIn { get; set; }
        public double FadeOut { get; set; }
        public string Lut { get; set; }
    }

    public class TitleDto
    {
        public string Text { get; set; }
        public double Start { get; set; }
        public double Dur { get; set; }
        public int Style { get; set; }
    }

    /// <summary>Poore video ki aawaz (mobile ka "Master Sound").</summary>
    public class MasterSound
    {
        public double Bass { get; set; }      // 0 .. 12 dB
        public double Treble { get; set; }    // 0 .. 10 dB
        public double Clarity { get; set; }   // 0 .. 8 dB (aawaz saaf)
        public double Echo { get; set; }      // 0 .. 1
        public bool Loud { get; set; }        // aawaz barabar aur tez
        public bool IsOff { get { return Bass < 0.05 && Treble < 0.05 && Clarity < 0.05 && Echo < 0.02 && !Loud; } }
    }

    public class ProjectDto
    {
        public List<ClipDto> Clips { get; set; } = new List<ClipDto>();
        public List<TitleDto> Titles { get; set; } = new List<TitleDto>();
        public MasterSound Master { get; set; } = new MasterSound();
    }

    /// <summary>Mobile app (CutKaro Mobile) ki sarni: same naam, same asar.</summary>
    public static class Tables
    {
        public static readonly string[] LookNames =
        {
            "Normal", "Bright", "Contrast", "Warm", "Black & White", "Cool", "Vintage",
            "Cinematic", "Vibrant", "Faded", "Drama", "Sepia", "Neon"
        };

        public static readonly string[] TransNames =
        {
            "Koi nahi", "Black dip (chhota)", "Black dip (lamba)", "White flash (tez)", "White flash (dheema)",
            "Curtain", "Iris circle", "Blinds", "Wipe", "Diagonal wipe", "Quick fade (smooth cut)",
            "Flash burst", "Clock wipe", "Circle grow", "Split open", "Quick white fade", "Dissolve (crossfade)"
        };

        // ffmpeg xfade ke naam (har transition ka sabse paas wala asar)
        public static readonly string[] TransXfade =
        {
            "", "fadeblack", "fadeblack", "fadewhite", "fadewhite",
            "horzclose", "circleclose", "hlslice", "wipeleft", "diagtl", "fade",
            "fadewhite", "radial", "circleopen", "vertopen", "fadewhite", "fade"
        };

        // transition kitni der chalega (seconds); mobile ke "aadha samay" ka dugna
        public static readonly double[] TransDur =
        {
            0, 0.5, 1.2, 0.3, 0.9,
            1.0, 1.3, 1.2, 1.0, 1.1, 0.25,
            0.6, 1.1, 1.0, 1.0, 0.28, 0.8
        };

        public static readonly string[] TitleStyleNames =
        {
            "Subtitle", "YouTube Yellow", "Big Headline", "Lower Third", "Golden", "Outline", "Big Emoji", "News Ticker (chalti patti)"
        };
        public static readonly uint[] TitleFg = { 0xFFFFFFFF, 0xFFFFEB3B, 0xFFFFFFFF, 0xFFFFFFFF, 0xFFFFD54F, 0xFFFFFFFF, 0xFFFFFFFF, 0xFFFFFFFF };
        public static readonly uint[] TitleBg = { 0xAA000000, 0xCC000000, 0xDDD50000, 0xDDFF6F00, 0x99000000, 0x00000000, 0x00000000, 0xF0B71C1C };
        public static readonly double[] TitleSize = { 54, 60, 84, 52, 76, 64, 220, 50 };
        public static readonly bool[] TitleBold = { false, true, true, true, true, true, false, true };
        public static readonly int[] TitlePos = { 0, 0, 1, 2, 3, 0, 3, 0 };        // 0 neeche, 1 upar, 2 neeche-baayen, 3 beech me
        public static readonly bool[] TitleOutline = { false, false, false, false, false, true, false, false };

        public const int TickerStyle = 7;

        public static readonly string[] MasterPresetNames = { "Off", "Studio Voice", "Deep Bass", "Cinema", "Podcast", "Bright & Loud" };
        // [bass, treble, clarity, echo, loud(0/1)]  (yeh meri taraf se tay kiye mool-maan hain; slider se badal sakte ho)
        public static readonly double[][] MasterPresets =
        {
            new double[] { 0, 0, 0, 0, 0 },
            new double[] { 3, 2, 4, 0, 1 },
            new double[] { 10, 0, 0, 0, 1 },
            new double[] { 6, 3, 2, 0.15, 0 },
            new double[] { 2, 1, 6, 0, 1 },
            new double[] { 4, 6, 3, 0, 1 }
        };
    }
}
