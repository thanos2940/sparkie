using System.Numerics;
using Sparkie.Core.Color;
using Sparkie.Core.Lighting;
using Xunit;

namespace Sparkie.Core.Tests;

public class LightingScenesGoldenTests
{
    // Windows and Linux math libraries differ by about 1.3e-6 here; one 8-bit colour step is about 4e-3.
    private const float Tolerance = 1e-5f;

    private static readonly Dictionary<string, Vector3> GoldenLinearSingleSegment = new(StringComparer.Ordinal)
    {
        ["aurora"] = new(0.0130336136f, 0.561205208f, 0.709898233f),
        ["sunset"] = new(1f, 0.299384862f, 0.107036322f),
        ["fireplace"] = new(0.864123404f, 0.0879101306f, 0.00749406219f),
        ["ocean"] = new(0.00902929902f, 0.276014477f, 0.803073823f),
        ["cyberpunk"] = new(0.254453152f, 0.103580892f, 1f),
        ["forest"] = new(0.0872540772f, 0.531702578f, 0.0808446109f),
        ["candlelight"] = new(0.929277599f, 0.346752167f, 0.0700792372f),
        ["lavender"] = new(0.438387036f, 0.280205667f, 1f),
        ["ember"] = new(0.383415312f, 0.0355279148f, 0.014535442f),
        ["rainbow"] = new(0.861434996f, 0.529471636f, 0.0695545673f),
    };

    private static readonly Dictionary<string, Vector3[]> GoldenLinear20Segments = new(StringComparer.Ordinal)
    {
        ["aurora"] =
        [
            new(0.0223475546f, 0.527421772f, 0.75458777f),
            new(0.0616649538f, 0.401341558f, 0.801580071f),
            new(0.104460433f, 0.253815383f, 0.856280625f),
            new(0.131517813f, 0.150640324f, 0.894240141f),
            new(0.137920856f, 0.125357047f, 0.901676774f),
            new(0.122988045f, 0.219318971f, 0.818405449f),
            new(0.0910992324f, 0.41818437f, 0.660259008f),
            new(0.0518880337f, 0.658567607f, 0.489620507f),
            new(0.0277786404f, 0.804200888f, 0.39335084f),
            new(0.0249017254f, 0.792478442f, 0.381045699f),
            new(0.0183298215f, 0.752203107f, 0.352067888f),
            new(0.011289984f, 0.707299471f, 0.320330918f),
            new(0.00670152158f, 0.676859617f, 0.299180865f),
            new(0.00590544194f, 0.668321013f, 0.310851306f),
            new(0.00583030283f, 0.641666532f, 0.407286704f),
            new(0.00816936791f, 0.601638734f, 0.555879712f),
            new(0.0124970376f, 0.564893961f, 0.69570291f),
            new(0.0151963234f, 0.549679279f, 0.746275246f),
            new(0.0441739261f, 0.458283693f, 0.780378222f),
            new(0.0889557004f, 0.308921635f, 0.835893989f),
        ],
        ["sunset"] =
        [
            new(1f, 0.210965395f, 0.0986368656f),
            new(1f, 0.167375445f, 0.0936924815f),
            new(0.993243039f, 0.159257472f, 0.0969854891f),
            new(0.952570617f, 0.14258571f, 0.120953098f),
            new(0.891498327f, 0.117581733f, 0.158116668f),
            new(0.827696264f, 0.0914822295f, 0.198674187f),
            new(0.775768638f, 0.0702370405f, 0.233218729f),
            new(0.747599185f, 0.0587041155f, 0.252619803f),
            new(0.712322235f, 0.0604822412f, 0.26232636f),
            new(0.572716296f, 0.0701859593f, 0.299651146f),
            new(0.398968637f, 0.077429682f, 0.354878515f),
            new(0.252091885f, 0.0767280832f, 0.414351135f),
            new(0.157885954f, 0.0702431053f, 0.464175582f),
            new(0.118401684f, 0.0650321096f, 0.49000445f),
            new(0.132566363f, 0.0800520331f, 0.479661196f),
            new(0.205706954f, 0.140316099f, 0.434078515f),
            new(0.360663682f, 0.240282238f, 0.356053144f),
            new(0.599385083f, 0.364741981f, 0.255045742f),
            new(0.857721984f, 0.48064971f, 0.157595932f),
            new(0.998449862f, 0.538853705f, 0.107565075f),
        ],
        ["fireplace"] =
        [
            new(0.574309468f, 0.0426648892f, 0.00485075265f),
            new(0.941336572f, 0.138104618f, 0.0131357759f),
            new(0.950356841f, 0.160189718f, 0.0159995109f),
            new(0.666288376f, 0.0562848896f, 0.00568430126f),
            new(0.827511132f, 0.0818499848f, 0.00715763867f),
            new(0.70307076f, 0.0619420409f, 0.00601923466f),
            new(0.987547159f, 0.302728057f, 0.035459429f),
            new(0.907533765f, 0.0952032954f, 0.00789365172f),
            new(0.551722527f, 0.0394473299f, 0.00464701653f),
            new(0.723111928f, 0.0650705248f, 0.0062020123f),
            new(0.842167199f, 0.0842651501f, 0.00729222596f),
            new(0.999165118f, 0.415334523f, 0.0517072678f),
            new(0.768803775f, 0.0723181963f, 0.00661960244f),
            new(0.548211217f, 0.0389518924f, 0.00461536646f),
            new(0.682680488f, 0.0587920099f, 0.00583347678f),
            new(0.926959813f, 0.107730329f, 0.00928418338f),
            new(0.99725461f, 0.385637581f, 0.047362864f),
            new(0.656664312f, 0.0548235252f, 0.00559686124f),
            new(0.662904084f, 0.055769939f, 0.00565354526f),
            new(0.727012396f, 0.0656831712f, 0.00623761117f),
        ],
        ["ocean"] =
        [
            new(0.00878384709f, 0.269148111f, 0.793770909f),
            new(0.00590949506f, 0.159185618f, 0.631472766f),
            new(0.00548776984f, 0.100810178f, 0.529810011f),
            new(0.0055051893f, 0.095202595f, 0.519130349f),
            new(0.00580887496f, 0.152205482f, 0.620066702f),
            new(0.0106138289f, 0.310532182f, 0.795899868f),
            new(0.0408312082f, 0.576669931f, 0.696337819f),
            new(0.0193334147f, 0.373808026f, 0.653473854f),
            new(0.00771833956f, 0.173145264f, 0.621319532f),
            new(0.00762053579f, 0.142602056f, 0.61249876f),
            new(0.0100362822f, 0.246302128f, 0.637338519f),
            new(0.036166504f, 0.522622228f, 0.660215855f),
            new(0.0320370197f, 0.519362926f, 0.718591511f),
            new(0.0129736215f, 0.347079098f, 0.782882571f),
            new(0.008476004f, 0.26024738f, 0.7815938f),
            new(0.00781174004f, 0.239763692f, 0.753027022f),
            new(0.00841642916f, 0.258494318f, 0.779178858f),
            new(0.009415254f, 0.28592369f, 0.804515123f),
            new(0.0097912401f, 0.294405013f, 0.801560283f),
            new(0.00904737413f, 0.27651757f, 0.803752184f),
        ],
        ["cyberpunk"] =
        [
            new(0.119798213f, 0.520606816f, 0.99999994f),
            new(0.0169753283f, 0.740720749f, 0.99999994f),
            new(0.179990619f, 0.630796671f, 0.853428543f),
            new(0.574059188f, 0.355183601f, 0.529266477f),
            new(0.898113191f, 0.124693103f, 0.296003371f),
            new(0.999987185f, 0.0511421785f, 0.231481895f),
            new(0.999573529f, 0.0453690663f, 0.264953613f),
            new(0.999428809f, 0.0345920473f, 0.326757967f),
            new(0.999863207f, 0.0250122994f, 0.381087035f),
            new(0.957325399f, 0.0271885023f, 0.41234082f),
            new(0.680884898f, 0.0459030569f, 0.57422626f),
            new(0.405163288f, 0.0432272851f, 0.816462576f),
            new(0.276305616f, 0.0263804942f, 0.990438581f),
            new(0.261204839f, 0.0730815083f, 1f),
            new(0.207676604f, 0.274852633f, 1f),
            new(0.0963205993f, 0.57637465f, 1f),
            new(0.014980495f, 0.74503392f, 0.999516666f),
            new(0.246286735f, 0.584721506f, 0.796318769f),
            new(0.645776927f, 0.304518521f, 0.474679708f),
            new(0.936388612f, 0.0971725062f, 0.270968378f),
        ],
        ["forest"] =
        [
            new(0.114504397f, 0.58845073f, 0.0870119929f),
            new(0.124006733f, 0.604209304f, 0.0885727704f),
            new(0.169603586f, 0.613093436f, 0.0865465105f),
            new(0.260476321f, 0.628614366f, 0.0825063884f),
            new(0.371125013f, 0.644361138f, 0.0775898993f),
            new(0.46335423f, 0.65538466f, 0.0734978616f),
            new(0.485858828f, 0.654498518f, 0.0723236799f),
            new(0.372990131f, 0.566954911f, 0.0729278326f),
            new(0.208904356f, 0.426232934f, 0.0711997747f),
            new(0.0853009894f, 0.299726933f, 0.0657911152f),
            new(0.0244605485f, 0.221318051f, 0.0597655401f),
            new(0.011683099f, 0.202481568f, 0.0578702763f),
            new(0.013443213f, 0.225208104f, 0.0593370497f),
            new(0.0171256121f, 0.271226764f, 0.0616647005f),
            new(0.0218817331f, 0.328402519f, 0.0636051446f),
            new(0.0260419585f, 0.376892775f, 0.0646010339f),
            new(0.0277537704f, 0.392699689f, 0.064937681f),
            new(0.038504649f, 0.419993848f, 0.0681651533f),
            new(0.0608858019f, 0.473309696f, 0.0743149817f),
            new(0.0895793587f, 0.536672115f, 0.0813914835f),
        ],
        ["candlelight"] =
        [
            new(0.910316825f, 0.322809219f, 0.0614778399f),
            new(0.877155125f, 0.283252954f, 0.0476560295f),
            new(0.862864554f, 0.267083615f, 0.0421595573f),
            new(0.880548716f, 0.287168503f, 0.0490012467f),
            new(0.924315333f, 0.340390563f, 0.0677777231f),
            new(0.970835567f, 0.402792364f, 0.090821594f),
            new(0.993225396f, 0.435115069f, 0.1031335f),
            new(0.977711558f, 0.412555903f, 0.094515115f),
            new(0.931751847f, 0.349950194f, 0.0712406039f),
            new(0.879532278f, 0.285992444f, 0.04859671f),
            new(0.847083211f, 0.249821424f, 0.0363990963f),
            new(0.84671098f, 0.249421984f, 0.036267221f),
            new(0.871849716f, 0.277189374f, 0.0455838442f),
            new(0.904265583f, 0.315373451f, 0.0588413477f),
            new(0.927213669f, 0.344098121f, 0.0691176653f),
            new(0.934894979f, 0.354037523f, 0.0727289617f),
            new(0.93221575f, 0.350551844f, 0.0714592934f),
            new(0.927084804f, 0.343931973f, 0.069057554f),
            new(0.922704577f, 0.338340461f, 0.0670383275f),
            new(0.916339755f, 0.330307335f, 0.0641535819f),
        ],
        ["lavender"] =
        [
            new(0.508537412f, 0.264176965f, 1f),
            new(0.548234046f, 0.255025715f, 1f),
            new(0.562382281f, 0.256685495f, 0.987984657f),
            new(0.61530304f, 0.268679529f, 0.929579973f),
            new(0.699209034f, 0.284926772f, 0.84553647f),
            new(0.794534504f, 0.300044f, 0.760284066f),
            new(0.874061465f, 0.310446501f, 0.695851564f),
            new(0.904302061f, 0.314049661f, 0.672550917f),
            new(0.825132012f, 0.327290803f, 0.696910262f),
            new(0.657139421f, 0.354012012f, 0.752567649f),
            new(0.46870327f, 0.381294131f, 0.822829723f),
            new(0.311874449f, 0.401211143f, 0.889508486f),
            new(0.220954522f, 0.411277622f, 0.932559729f),
            new(0.210609853f, 0.410106599f, 0.940167189f),
            new(0.223560542f, 0.394078821f, 0.949956656f),
            new(0.243374273f, 0.369426906f, 0.965154767f),
            new(0.264137596f, 0.343415469f, 0.981385231f),
            new(0.28047055f, 0.322817475f, 0.994386017f),
            new(0.28742674f, 0.314006805f, 0.999988079f),
            new(0.306741446f, 0.309727401f, 1f),
        ],
        ["ember"] =
        [
            new(0.53184849f, 0.0959676802f, 0.0189742148f),
            new(0.436432302f, 0.0550398603f, 0.0161933377f),
            new(0.410196006f, 0.0450771563f, 0.0153834596f),
            new(0.462743104f, 0.0656091422f, 0.0169853121f),
            new(0.613910139f, 0.136525154f, 0.02117531f),
            new(0.892188311f, 0.305017143f, 0.0275112092f),
            new(0.999999762f, 0.285898685f, 0.0278325081f),
            new(0.999999583f, 0.162644833f, 0.0176700503f),
            new(0.927741647f, 0.0844546258f, 0.0111902952f),
            new(0.808479488f, 0.0505393073f, 0.0103790462f),
            new(0.738107681f, 0.03264172f, 0.00982823968f),
            new(0.715333045f, 0.0272108223f, 0.00963773578f),
            new(0.735484898f, 0.0320070013f, 0.00980658829f),
            new(0.79128021f, 0.0460131988f, 0.0102496147f),
            new(0.872262776f, 0.0681408346f, 0.010831356f),
            new(0.964681983f, 0.0958105326f, 0.0114122629f),
            new(0.999999821f, 0.139383882f, 0.0151996762f),
            new(1f, 0.183970615f, 0.0198253095f),
            new(1f, 0.214882433f, 0.0227100551f),
            new(0.999999821f, 0.232801288f, 0.0242241621f),
        ],
        ["rainbow"] =
        [
            new(0.299637854f, 0.681989789f, 0.173969805f),
            new(0.082473211f, 0.73901552f, 0.224525809f),
            new(0.0538396686f, 0.725787759f, 0.267196387f),
            new(0.0392504111f, 0.625877023f, 0.464137584f),
            new(0.0337217152f, 0.496164024f, 0.748060703f),
            new(0.0385015607f, 0.402838796f, 0.971889853f),
            new(0.0673329979f, 0.372958392f, 1f),
            new(0.2035041f, 0.282080472f, 1f),
            new(0.367849231f, 0.173449263f, 1f),
            new(0.478129566f, 0.101423681f, 1f),
            new(0.512515247f, 0.0976756364f, 0.923364997f),
            new(0.635339379f, 0.108678386f, 0.586312771f),
            new(0.825202584f, 0.0950597376f, 0.266443491f),
            new(0.980335414f, 0.0687853843f, 0.104838505f),
            new(1f, 0.0837840363f, 0.0887270421f),
            new(1f, 0.188690007f, 0.0873621851f),
            new(1f, 0.345865101f, 0.0763795972f),
            new(0.999999762f, 0.474520266f, 0.0527086556f),
            new(0.938196361f, 0.508204877f, 0.0575324893f),
            new(0.641432166f, 0.58991152f, 0.106695533f),
        ],
    };

    private static readonly Vector2[] SpatialGoldenCoords =
    [
        new(0.1f, 0.2f),
        new(0.85f, 0.15f),
        new(0.25f, 0.8f),
        new(0.9f, 0.9f),
    ];

    private static readonly int[] SpatialGoldenAngles = [0, 90, 180, 270];

    private static readonly Dictionary<(string SceneId, int Degrees), Vector3[]> GoldenSpatial = new()
    {
        [("aurora", 0)] = [new(0.00924822688f, 0.693879008f, 0.310968399f), new(0.0250781104f, 0.793536484f, 0.381813318f), new(0.00631289184f, 0.6281721f, 0.456905514f), new(0.0185858682f, 0.753800929f, 0.353208303f)],
        [("aurora", 90)] = [new(0.00574396551f, 0.661214471f, 0.336347044f), new(0.00609871745f, 0.672777891f, 0.296368629f), new(0.0280327648f, 0.802678168f, 0.394335955f), new(0.0185854211f, 0.753801286f, 0.353208423f)],
        [("aurora", 180)] = [new(0.0400177166f, 0.730465055f, 0.441546649f), new(0.0201675147f, 0.763612211f, 0.360228598f), new(0.134844467f, 0.144741789f, 0.883902907f), new(0.0260511041f, 0.799372017f, 0.386052519f)],
        [("aurora", 270)] = [new(0.113274232f, 0.280200303f, 0.767783344f), new(0.0770986155f, 0.504543066f, 0.596921861f), new(0.0129330829f, 0.717962205f, 0.327810168f), new(0.0260511041f, 0.799372017f, 0.386052519f)],
        [("sunset", 0)] = [new(0.916394472f, 0.505261242f, 0.136525333f), new(0.441154063f, 0.0762996897f, 0.340310097f), new(0.99999994f, 0.40659976f, 0.112644196f), new(0.283924818f, 0.0776397139f, 0.400011063f)],
        [("sunset", 90)] = [new(1f, 0.492954791f, 0.111177027f), new(1f, 0.538270712f, 0.107168466f), new(0.613446057f, 0.0676481426f, 0.288236856f), new(0.283924818f, 0.0776397139f, 0.400011063f)],
        [("sunset", 180)] = [new(0.146382511f, 0.0926436409f, 0.470228851f), new(1f, 0.263482332f, 0.103939027f), new(0.219802827f, 0.0752288401f, 0.430009663f), new(1f, 0.355128556f, 0.110746294f)],
        [("sunset", 270)] = [new(0.14132686f, 0.068295911f, 0.47453028f), new(0.117061973f, 0.0648965836f, 0.490951627f), new(1f, 0.194741443f, 0.0968468785f), new(1f, 0.355128229f, 0.110746205f)],
        [("fireplace", 0)] = [new(0.933958828f, 0.121872097f, 0.0110639632f), new(0.431963027f, 0.0233821049f, 0.00357379764f), new(0.925853372f, 0.105595365f, 0.00901767612f), new(0.97276938f, 0.231056988f, 0.02548787f)],
        [("fireplace", 90)] = [new(0.964515209f, 0.201519221f, 0.0214824528f), new(0.545170665f, 0.0385243297f, 0.00458792597f), new(0.938396633f, 0.13145794f, 0.0122839361f), new(0.933675826f, 0.121278107f, 0.0109888017f)],
        [("fireplace", 180)] = [new(0.390910745f, 0.018324323f, 0.00320924073f), new(0.960080624f, 0.187509224f, 0.019607082f), new(0.967790067f, 0.212637037f, 0.0229822397f), new(0.870711505f, 0.0890095085f, 0.0075546056f)],
        [("fireplace", 270)] = [new(0.911906779f, 0.0959441513f, 0.00793392956f), new(0.97841841f, 0.254746437f, 0.0287466645f), new(0.979866624f, 0.261422932f, 0.029671967f), new(0.649288535f, 0.0537089929f, 0.00552988797f)],
        [("ocean", 0)] = [new(0.00868158042f, 0.266217053f, 0.789776206f), new(0.00800359249f, 0.245891646f, 0.761655688f), new(0.0288122594f, 0.496291041f, 0.727441251f), new(0.0162056834f, 0.386128664f, 0.768706083f)],
        [("ocean", 90)] = [new(0.0129892528f, 0.347293913f, 0.782805204f), new(0.00910258293f, 0.278037816f, 0.805799782f), new(0.00564644486f, 0.138356328f, 0.596905112f), new(0.0162058026f, 0.386128485f, 0.768706143f)],
        [("ocean", 180)] = [new(0.00829234719f, 0.254780352f, 0.774045348f), new(0.00562079996f, 0.135699272f, 0.592374384f), new(0.00917136669f, 0.279869676f, 0.806614876f), new(0.00724671781f, 0.220498487f, 0.725404799f)],
        [("ocean", 270)] = [new(0.00728574395f, 0.221890837f, 0.72742784f), new(0.00731185824f, 0.222829387f, 0.728788853f), new(0.00548804551f, 0.100741819f, 0.529681206f), new(0.00724666566f, 0.220498294f, 0.725404561f)],
        [("cyberpunk", 0)] = [new(0.999404788f, 0.0397361368f, 0.297358632f), new(0.99939537f, 0.0376447588f, 0.309332103f), new(0.822102368f, 0.038150847f, 0.484825015f), new(0.999734282f, 0.0270132422f, 0.369779706f)],
        [("cyberpunk", 90)] = [new(0.999999881f, 0.0231534168f, 0.391572237f), new(0.999639928f, 0.0287047476f, 0.360206395f), new(0.99970293f, 0.0476077124f, 0.252008021f), new(0.999734282f, 0.0270132422f, 0.369779706f)],
        [("cyberpunk", 180)] = [new(0.38996622f, 0.484479964f, 0.675952315f), new(0.315095216f, 0.536783814f, 0.738074362f), new(0.17290242f, 0.380183756f, 1f), new(0.0273899734f, 0.736463785f, 0.988344312f)],
        [("cyberpunk", 270)] = [new(0.0523062944f, 0.671867907f, 1f), new(0.0562216341f, 0.716539264f, 0.962499738f), new(0.710679412f, 0.258510411f, 0.426641047f), new(0.0273896605f, 0.736463785f, 0.988343835f)],
        [("forest", 0)] = [new(0.0262499005f, 0.379288942f, 0.0646369308f), new(0.02221095f, 0.21797958f, 0.0594485849f), new(0.0627747625f, 0.477633119f, 0.0748054832f), new(0.0117316507f, 0.203117132f, 0.0579145774f)],
        [("forest", 90)] = [new(0.039736025f, 0.423041821f, 0.0685220659f), new(0.0280512758f, 0.39347291f, 0.0650299937f), new(0.0790817887f, 0.292466015f, 0.0653346628f), new(0.0117316507f, 0.203117132f, 0.0579145774f)],
        [("forest", 180)] = [new(0.0117316507f, 0.203117132f, 0.0579145774f), new(0.0280512758f, 0.39347291f, 0.0650299937f), new(0.198308259f, 0.416330725f, 0.0709272474f), new(0.026249826f, 0.379288942f, 0.0646368861f)],
        [("forest", 270)] = [new(0.0790818483f, 0.292466044f, 0.0653346181f), new(0.02221095f, 0.21797958f, 0.0594485849f), new(0.039736025f, 0.423041821f, 0.0685220659f), new(0.0262499005f, 0.379288942f, 0.0646369308f)],
        [("candlelight", 0)] = [new(0.936831534f, 0.356568873f, 0.0736531317f), new(0.84168303f, 0.244055778f, 0.0345010161f), new(0.87709713f, 0.283186138f, 0.0476332307f), new(0.95405513f, 0.37956059f, 0.0821249783f)],
        [("candlelight", 90)] = [new(0.988807797f, 0.42861557f, 0.100638628f), new(0.834057212f, 0.23603344f, 0.0318829268f), new(0.895677686f, 0.304989427f, 0.0551884472f), new(0.948804438f, 0.372460991f, 0.0794939995f)],
        [("candlelight", 180)] = [new(0.91891706f, 0.33354646f, 0.0653144717f), new(0.924537003f, 0.340673208f, 0.0678797364f), new(0.899983764f, 0.310171455f, 0.0570071042f), new(0.935554624f, 0.354897708f, 0.0730430186f)],
        [("candlelight", 270)] = [new(0.910865426f, 0.323487729f, 0.0617193878f), new(0.967656434f, 0.398327678f, 0.0891398191f), new(0.870598137f, 0.275769621f, 0.0451006293f), new(0.899379313f, 0.309441388f, 0.0567504466f)],
        [("lavender", 0)] = [new(0.284462571f, 0.317764193f, 0.997595668f), new(0.441186607f, 0.384993494f, 0.833924532f), new(0.383364975f, 0.292637974f, 1f), new(0.292708874f, 0.403433561f, 0.898284078f)],
        [("lavender", 90)] = [new(0.323289156f, 0.30605939f, 1f), new(0.289973408f, 0.313430488f, 1f), new(0.627621531f, 0.358490586f, 0.76297605f), new(0.292708874f, 0.403433383f, 0.898284018f)],
        [("lavender", 180)] = [new(0.214303508f, 0.405541897f, 0.942947984f), new(0.398776591f, 0.289168477f, 1f), new(0.403568864f, 0.389916867f, 0.849485874f), new(0.334863663f, 0.303486705f, 1f)],
        [("lavender", 270)] = [new(0.268317223f, 0.406186879f, 0.909676313f), new(0.209300831f, 0.412475049f, 0.938353539f), new(0.469489396f, 0.273122489f, 1f), new(0.334863663f, 0.303486705f, 1f)],
        [("ember", 0)] = [new(1f, 0.342197001f, 0.0297598243f), new(0.99999994f, 0.269562602f, 0.0268800855f), new(0.9615556f, 0.0948343575f, 0.011394009f), new(0.977709174f, 0.365095496f, 0.0291508138f)],
        [("ember", 90)] = [new(1f, 0.217519447f, 0.0229409635f), new(0.691735506f, 0.179104507f, 0.0231140405f), new(0.70272243f, 0.0242820717f, 0.00952965766f), new(0.893246055f, 0.0742040724f, 0.0109708011f)],
        [("ember", 180)] = [new(0.485602379f, 0.0752448961f, 0.017657578f), new(0.999999404f, 0.149951696f, 0.0163354874f), new(0.678947628f, 0.0189174507f, 0.00932054222f), new(0.875414908f, 0.293656647f, 0.0271737576f)],
        [("ember", 270)] = [new(0.558510005f, 0.108629823f, 0.0197078288f), new(0.999999523f, 0.145861462f, 0.0158983618f), new(0.83166486f, 0.0567904003f, 0.0105485022f), new(0.786926806f, 0.236143291f, 0.0253039896f)],
        [("rainbow", 0)] = [new(0.673839152f, 0.108234495f, 0.506212652f), new(0.090049088f, 0.357756436f, 1f), new(1f, 0.0998826995f, 0.088722378f), new(0.240386695f, 0.257587701f, 1f)],
        [("rainbow", 90)] = [new(0.995342851f, 0.0657575279f, 0.0924138278f), new(0.867112458f, 0.0889820606f, 0.216052189f), new(0.0392911881f, 0.394230694f, 0.993346214f), new(0.240386337f, 0.25758782f, 1f)],
        [("rainbow", 180)] = [new(0.240386695f, 0.257587701f, 1f), new(0.867112458f, 0.0889820606f, 0.216052189f), new(0.0343471169f, 0.470079422f, 0.808989286f), new(0.673839211f, 0.108234391f, 0.506213129f)],
        [("rainbow", 270)] = [new(0.0392911881f, 0.394230694f, 0.993346214f), new(0.0900490433f, 0.357756406f, 1f), new(0.995342851f, 0.0657575279f, 0.0924138278f), new(0.67383939f, 0.108234465f, 0.506212473f)],
    };

    [Fact]
    public void AllScenes_RenderLinear_MatchesGoldenOutputs_For1SegmentAnd20Segments()
    {
        Assert.Equal(10, LightingScenes.All.Count);
        Span<Vector3> single = stackalloc Vector3[1];
        var multi = new Vector3[20];

        foreach (var scene in LightingScenes.All)
        {
            scene.RenderLinear(single, 1.75);
            AssertVectorNear(GoldenLinearSingleSegment[scene.Id], single[0], $"{scene.Id} 1D[1]");

            scene.RenderLinear(multi, 2.35);
            var expectedMulti = GoldenLinear20Segments[scene.Id];
            for (var i = 0; i < multi.Length; i++)
            {
                AssertVectorNear(expectedMulti[i], multi[i], $"{scene.Id} 1D[20][{i}]");
            }
        }
    }

    [Fact]
    public void AllScenes_RenderSpatial_MatchesGoldenOutputs_AcrossCardinalAngles()
    {
        var actual = new Vector3[SpatialGoldenCoords.Length];

        foreach (var scene in LightingScenes.All)
        {
            foreach (var deg in SpatialGoldenAngles)
            {
                var rad = (float)(deg * (Math.PI / 180.0));
                scene.RenderSpatial(actual, SpatialGoldenCoords, 1.5, rad);

                var expected = GoldenSpatial[(scene.Id, deg)];
                for (var i = 0; i < actual.Length; i++)
                {
                    AssertVectorNear(expected[i], actual[i], $"{scene.Id} 2D@{deg}[{i}]");
                }
            }
        }
    }

    [Fact]
    public void AllScenes_HandleEmptyDestination_ShortCoords_AndNonFiniteInputsSafely()
    {
        Vector2[] shortCoords = [new(0.2f, 0.8f)];
        Vector2[] badCoords =
        [
            new(float.NaN, float.PositiveInfinity),
            new(float.NegativeInfinity, float.NaN),
            new(float.PositiveInfinity, float.NegativeInfinity),
            new(0.25f, float.NaN),
        ];
        float[] badAngles = [float.NaN, float.PositiveInfinity, float.NegativeInfinity];

        Span<Vector3> outShort = stackalloc Vector3[5];
        Span<Vector3> outEmptyCoords = stackalloc Vector3[4];
        Span<Vector3> outBad = stackalloc Vector3[4];

        foreach (var scene in LightingScenes.All)
        {
            // Empty destination spans must be a safe no-op.
            scene.RenderLinear(Span<Vector3>.Empty, 1.0);
            scene.RenderSpatial(Span<Vector3>.Empty, SpatialGoldenCoords, 1.0, 0f);
            scene.RenderSpatial(Span<Vector3>.Empty, ReadOnlySpan<Vector2>.Empty, 1.0, float.NaN);

            // Short and empty coordinate spans must fall back cleanly to finite linear RGB in [0, 1].
            scene.RenderSpatial(outShort, shortCoords, 1.25, 0.5f);
            for (var i = 0; i < outShort.Length; i++)
            {
                AssertFiniteUnitRgb(outShort[i], $"{scene.Id} shortCoords[{i}]");
            }

            scene.RenderSpatial(outEmptyCoords, ReadOnlySpan<Vector2>.Empty, 1.25, 0.5f);
            for (var i = 0; i < outEmptyCoords.Length; i++)
            {
                AssertFiniteUnitRgb(outEmptyCoords[i], $"{scene.Id} emptyCoords[{i}]");
            }

            // Non-finite angles and coordinates must produce finite linear RGB in [0, 1].
            foreach (var badAngle in badAngles)
            {
                scene.RenderSpatial(outBad, badCoords, 1.5, badAngle);
                for (var i = 0; i < outBad.Length; i++)
                {
                    AssertFiniteUnitRgb(outBad[i], $"{scene.Id} badAngle={badAngle}[{i}]");
                }
            }
        }
    }

    [Fact]
    public void SpatialFlow_SanitizesNonFiniteValues_HandlesShortSpans_AndRotatesCoordinates()
    {
        Vector2[] coords = [new(0.25f, 0.75f), new(float.NaN, float.PositiveInfinity)];

        // Non-finite angle falls back to 0 radians (dirX = 1, dirY = 0).
        var nanFlow = new SpatialFlow(coords, count: 4, angleRadians: float.NaN);
        Assert.Equal((0.25, 0.75), nanFlow.SafeCoord(0));
        Assert.Equal((0.5, 0.5), nanFlow.SafeCoord(1));
        Assert.Equal((2.5 / 4.0, 0.5), nanFlow.SafeCoord(2));
        Assert.Equal(0.25, nanFlow.ProjectAlong(0), precision: 12);
        Assert.Equal((0.25, 0.75), nanFlow.Project(0));

        // 90-degree rotation maps (x, y) -> u = y, v = -x.
        var flow90 = new SpatialFlow(coords, count: 2, angleRadians: (float)(Math.PI / 2.0));
        var (u90, v90) = flow90.Project(0);
        Assert.Equal(0.75, u90, precision: 6);
        Assert.Equal(-0.25, v90, precision: 6);
        Assert.Equal(u90, flow90.ProjectAlong(0), precision: 12);

        // Single-segment short-span fallback returns (0.5, 0.5).
        var singleFallback = new SpatialFlow(ReadOnlySpan<Vector2>.Empty, count: 1, angleRadians: 0f);
        Assert.Equal((0.5, 0.5), singleFallback.SafeCoord(0));
    }

    [Fact]
    public void SharedOkLabSamplingHelpers_WrapClampAndInterpolateConsistently()
    {
        Vector3[] palette =
        [
            OkLab.FromSrgb(new Vector3(1f, 0f, 0f)),
            OkLab.FromSrgb(new Vector3(0f, 1f, 0f)),
            OkLab.FromSrgb(new Vector3(0f, 0f, 1f)),
        ];

        // Wrapped smoothstep sampling wraps negative and >1 positions identically.
        var posWrapA = LightingScenes.SampleWrappedSmoothPalette(palette, 0.25);
        var posWrapB = LightingScenes.SampleWrappedSmoothPalette(palette, 1.25);
        var posWrapC = LightingScenes.SampleWrappedSmoothPalette(palette, -0.75);
        AssertVectorNear(posWrapA, posWrapB, "SampleWrappedSmoothPalette +1 wrap");
        AssertVectorNear(posWrapA, posWrapC, "SampleWrappedSmoothPalette -1 wrap");

        // Clamped palette sampling clamps out-of-range inputs to endpoints.
        var clampedLow = LightingScenes.SampleClampedPalette(palette, -0.5);
        var clampedZero = LightingScenes.SampleClampedPalette(palette, 0.0);
        var clampedHigh = LightingScenes.SampleClampedPalette(palette, 1.5);
        var clampedOne = LightingScenes.SampleClampedPalette(palette, 1.0);
        AssertVectorNear(clampedZero, clampedLow, "SampleClampedPalette low clamp");
        AssertVectorNear(clampedOne, clampedHigh, "SampleClampedPalette high clamp");

        // Hearth and candle ramps clamp below 0 and above 1 and produce valid linear RGB.
        AssertVectorNear(LightingScenes.SampleHearthRamp(0.0), LightingScenes.SampleHearthRamp(-2.0), "SampleHearthRamp low clamp");
        AssertVectorNear(LightingScenes.SampleHearthRamp(1.0), LightingScenes.SampleHearthRamp(2.0), "SampleHearthRamp high clamp");
        AssertVectorNear(LightingScenes.SampleCandleRamp(0.0), LightingScenes.SampleCandleRamp(-2.0), "SampleCandleRamp low clamp");
        AssertVectorNear(LightingScenes.SampleCandleRamp(1.0), LightingScenes.SampleCandleRamp(2.0), "SampleCandleRamp high clamp");
        AssertFiniteUnitRgb(LightingScenes.SampleOceanWave(0.4, 1.2), "SampleOceanWave");
    }

    private static void AssertVectorNear(Vector3 expected, Vector3 actual, string label)
    {
        Assert.True(
            MathF.Abs(expected.X - actual.X) <= Tolerance &&
            MathF.Abs(expected.Y - actual.Y) <= Tolerance &&
            MathF.Abs(expected.Z - actual.Z) <= Tolerance,
            $"{label}: expected ({expected.X:G9}, {expected.Y:G9}, {expected.Z:G9}), actual ({actual.X:G9}, {actual.Y:G9}, {actual.Z:G9}).");
    }

    private static void AssertFiniteUnitRgb(Vector3 v, string label)
    {
        Assert.True(float.IsFinite(v.X) && v.X is >= 0f and <= 1f, $"{label} R out of range: {v.X}");
        Assert.True(float.IsFinite(v.Y) && v.Y is >= 0f and <= 1f, $"{label} G out of range: {v.Y}");
        Assert.True(float.IsFinite(v.Z) && v.Z is >= 0f and <= 1f, $"{label} B out of range: {v.Z}");
    }
}
