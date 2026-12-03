using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace QuickBooksIPCContracts
{
    [DataContract]
    public class QBItem
    {
        [DataMember]
        public string Number { get; set; }

        [DataMember]
        public string Description { get; set; }

        [DataMember]
        public double Rate { get; set; }

        [DataMember]
        public int Quantity { get; set; }

        [DataMember]
        public string AccountName { get; set; }

        [DataMember]
        public bool Active { get; set; }
    }

    [DataContract]
    public class QBOrder
    {
        [DataMember]
        public QBQuoteDiscount Discount { get; set; }

        [DataMember]
        public string QuoteNumber { get; set; }

        [DataMember]
        public QBCustomer Customer { get; set; }

        [DataMember]
        public DateTime DueDate { get; set; }

        [DataMember]
        public List<QBItem> Items { get; set; }
    }

    [DataContract]
    public sealed class QBTransactionIdentity
    {
        [DataMember]
        public string TransactionKey { get; set; }

        [DataMember]
        public string TransactionId { get; set; }

        [DataMember]
        public string AssignedReference { get; set; }
    }

    [DataContract]
    public sealed class QBEstimateReference
    {
        [DataMember]
        public string TransactionKey { get; set; }

        [DataMember]
        public string Reference { get; set; }

        [DataMember]
        public string TransactionId { get; set; }
    }

    [DataContract]
    public enum QBQuoteTransactionType
    {
        [EnumMember]
        Estimate,

        [EnumMember]
        SalesOrder
    }

    [DataContract]
    public class QBQuoteUploadLine
    {
        [DataMember]
        public string Description { get; set; }

        [DataMember]
        public int Quantity { get; set; }

        [DataMember]
        public double Rate { get; set; }

        [DataMember]
        public string OverrideNumber { get; set; }
    }

    [DataContract]
    public sealed class QBQuoteDiscount
    {
        [DataMember] public decimal Amount { get; set; }
        [DataMember] public string Description { get; set; }
        [DataMember] public string DiscountItemListId { get; set; }
        [DataMember] public string SubtotalItemListId { get; set; }
    }

    [DataContract]
    public class QBQuoteUploadRequest
    {
        [DataMember] public decimal DiscountAmount { get; set; }
        [DataMember] public string DiscountDescription { get; set; }

        [DataMember]
        public string QuoteKind { get; set; }

        [DataMember]
        public List<string> ApprovedTestCompanyFingerprints { get; set; }

        [DataMember]
        public string ConfirmedTransactionId { get; set; }

        [DataMember]
        public QBQuoteTransactionType TransactionType { get; set; }

        [DataMember]
        public string QuoteNumber { get; set; }

        [DataMember]
        public string CustomerAccountNumber { get; set; }

        [DataMember]
        public string CustomerName { get; set; }

        [DataMember]
        public QBCustomer Customer { get; set; }

        [DataMember]
        public string CustomerPO { get; set; }

        [DataMember]
        public DateTime DueDate { get; set; }

        [DataMember]
        public List<QBQuoteUploadLine> Lines { get; set; }
    }

    [DataContract]
    public class QBQuoteUploadResolvedLine
    {
        [DataMember]
        public string Number { get; set; }

        [DataMember]
        public string Description { get; set; }

        [DataMember]
        public int Quantity { get; set; }

        [DataMember]
        public double Rate { get; set; }

        [DataMember]
        public bool CreatedItem { get; set; }
    }

    [DataContract]
    public class QBQuoteUploadResult
    {
        [DataMember]
        public string TransactionKey { get; set; }

        [DataMember]
        public QBQuoteTransactionType TransactionType { get; set; }

        [DataMember]
        public string CustomerName { get; set; }

        [DataMember]
        public string QuoteNumber { get; set; }

        [DataMember]
        public string TransactionId { get; set; }

        [DataMember]
        public string AssignedReference { get; set; }

        [DataMember]
        public List<QBQuoteUploadResolvedLine> Lines { get; set; }
    }

    [DataContract]
    public class QBCommercialTermsCatalog
    {
        [DataMember]
        public List<string> CreditTerms { get; set; }

        [DataMember]
        public List<string> ShippingMethods { get; set; }

        [DataMember]
        public DateTime RefreshedAtUtc { get; set; }
    }

    [DataContract]
    public class QBCustomerCommercialTerms
    {
        [DataMember]
        public string CreditTerms { get; set; }

        [DataMember]
        public string ShippingTerms { get; set; }
    }

    [DataContract]
    public class QBCustomerCommercialTermsRecord
    {
        public string ListId { get; set; }

        [DataMember]
        public string AccountNumber { get; set; }

        [DataMember]
        public string CreditTerms { get; set; }

        [DataMember]
        public string ShippingTerms { get; set; }
    }

    [DataContract]
    public class QBCustomer
    {
        [DataMember]
        public string Name { get; set; }

        [DataMember]
        public string AccountNumber { get; set; }

        [DataMember]
        public string PO { get; set; }
    }

    [DataContract]
    public class QBStatusResponse<T>
    {
        [DataMember]
        public string StatusMessage { get; set; }

        [DataMember]
        public int StatusCode { get; set; }
        
        [DataMember]
        public T Data { get; set; }
    }
}
