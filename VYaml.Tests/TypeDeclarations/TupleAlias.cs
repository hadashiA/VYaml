using VYaml.Annotations;
using IntStringPair = (int, string);

namespace VYaml.Tests.TypeDeclarations
{
    [YamlObject]
    public partial class WithTupleAlias
    {
        public int Id { get; set; }
        public IntStringPair Pair { get; set; }
    }
}
