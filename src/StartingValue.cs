namespace IbkrToEtax
{
    /// <summary>
    /// Value of a position at the start of the period. Only shown in the PDF, never written to the XML.
    /// </summary>
    public record StartingValue(decimal Quantity, decimal UnitPrice, decimal ValueChf);
}
