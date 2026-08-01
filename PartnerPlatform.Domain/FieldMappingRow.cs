using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace PartnerPlatform.Domain
{
    public class FieldMappingRow
    {
        public Guid Id { get; set; }
        public Guid ContractMappingId { get; set; }
        public string Direction { get; set; }
        public string SourceField { get; set; }
        public string TargetField { get; set; }
        public string Transform { get; set; }
        public string TransformArgs { get; set; }
    }
}
