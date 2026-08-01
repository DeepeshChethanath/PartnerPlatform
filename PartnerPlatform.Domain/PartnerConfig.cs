using System.Xml.Linq;

namespace PartnerPlatform.Domain
{
    public class PartnerConfig
    {
        public Guid Id { get; set; }
        public string PartnerName { get; set; }
        public string PartnerCode { get; set; }
        public AuthConfig AuthConfig { get; set; }
        public RateLimit RateLimiting { get; set; }
        public string BackendBaseUrl { get; set; }
        public List<ContractMapping> ContractMappings { get; set; } = new();
        public bool IsActive { get; set; } = false;
    }
  
    public class ContractMapping
    {
        public Guid Id { get; set; }
        public string SourceOperationId { get; set; }   // e.g. "createOrder" — matches the canonical OpenAPI spec
        public string TargetPath { get; set; }           // partner's actual path, e.g. "/v2/orders"
        public string TargetHttpMethod { get; set; } = "POST";

        public List<FieldMapping> RequestMappings { get; set; } = new();
        public List<FieldMapping> ResponseMappings { get; set; } = new();
    }
    public enum FieldTransform
    {
        None,           // straight copy, no change to the value
        DateFormat,     // reformat a date/time value
        UnitConversion  // e.g. km to miles, kg to lb
    }

    public class FieldMapping
    {
        public string SourceField { get; set; }   // canonical side, e.g. "order.placedAt"
        public string TargetField { get; set; }   // partner side, e.g. "orderDate"
        public FieldTransform Transform { get; set; } = FieldTransform.None;
        public string TransformArgs { get; set; } // the "how" — e.g. "dd-MM-yyyy" for DateFormat
    }
    public class AuthConfig
    {
        public AuthType Type { get; set; }
        public string RequestHeader { get; set; }
        public string Issuer { get; set; }
        public string KeyVaultSecretName { get; set; }
    }
    public class RateLimit 
    {
        public int Calls { get; set; }
        public int RenewalPeriod { get; set; }
    }
    public enum AuthType { Hmac , Jwt }
}
