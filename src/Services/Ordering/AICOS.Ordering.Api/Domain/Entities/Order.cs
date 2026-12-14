using AICOS.BuildingBlocks.Domain;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.Ordering.Api.Domain.Enums;
using AICOS.Contracts.Serving;

namespace AICOS.Ordering.Api.Domain.Entities;

/// <summary>
/// An order placed at a branch (POS). It belongs to one brand (<see cref="TenantId"/>) and one branch. Money is handled by the Payment
/// service: this order only records what Payment reported (paid, refunded). Rule violations are <see cref="BusinessRuleException"/>s.
/// </summary>
public class Order : AuditableEntity<Guid>, IBranchScoped
{
    public const int NoteMaxLength = 500;

    public Guid TenantId { get; private set; }
    public string FulfillmentMode { get; private set; } = FulfillmentModes.WholeOrder;

    public void RequireWholeOrderOperation()
    {
        if (FulfillmentMode != FulfillmentModes.WholeOrder)
            throw new ConflictException("Use the item-level serving workflow.", "order.cup_serving_required");
    }

    public string OrderCode { get; private set; } = string.Empty;

    public Guid BranchId { get; private set; }

    public Guid? CashierId { get; private set; }

    public Guid? CustomerId { get; private set; }

    public Guid? TableId { get; private set; }

    public string? TableNumber { get; private set; }

    public string? DeliveryAddress { get; private set; }

    public OrderType Type { get; private set; }

    public OrderStatus Status { get; private set; }

    public PaymentStatus PaymentStatus { get; private set; }

    /// <summary>The method the payer chose at the counter, or the one that actually paid once <see cref="PaymentStatus"/> is Paid.</summary>
    public PaymentMethod? PaymentMethod { get; private set; }

    /// <summary>The provider that took the money (Cash, Mock, VietQR, Momo, ZaloPay); used by reports.</summary>
    public string? PaymentProvider { get; private set; }

    /// <summary>The payment in the Payment service that paid this order.</summary>
    public Guid? PaymentId { get; private set; }

    public DateTime? PaidAtUtc { get; private set; }

    public DateTime? ReadyAtUtc { get; private set; }

    public DateTime? DeliveredAtUtc { get; private set; }

    public Guid? DeliveredBy { get; private set; }

    public DateTime? CompletedAtUtc { get; private set; }

    public DateTime? CancelledAtUtc { get; private set; }

    public string? CancelledReason { get; private set; }

    public string? Note { get; private set; }

    public string? PromotionCode { get; private set; }

    public decimal DiscountAmount { get; private set; }

    public decimal RefundedAmount { get; private set; }

    public RefundStatus RefundStatus { get; private set; }

    /// <summary>Who cancelled a paid order as an exception (the manager) and why; the money follows through a refund.</summary>
    public Guid? ExceptionBy { get; private set; }

    /// <summary>Takeaway pickup (UC-21): the start of the slot the customer chose. Null for counter and dine-in orders.</summary>
    public DateTime? PickupSlotStartUtc { get; private set; }

    /// <summary>A customer pickup order that is still unpaid at this time is released (the slot is freed and a voucher is given back).</summary>
    public DateTime? PaymentDueAtUtc { get; private set; }

    /// <summary>Lets the app retry "place order" after a lost response without creating a second order. Unique per customer.</summary>
    public string? IdempotencyKey { get; private set; }

    /// <summary>
    /// SHA-256 of what the customer asked for in a pickup order, set with <see cref="IdempotencyKey"/>. The same key with another fingerprint is refused.
    /// Null for orders placed before the fingerprint existed and for every other kind of order.
    /// </summary>
    public string? IdempotencyFingerprint { get; private set; }

    /// <summary>The QR table session this order was placed in (several rounds share one bill). Null for counter and pickup orders.</summary>
    public Guid? TableSessionId { get; private set; }

    /// <summary>A guest ordered from the table QR code without staff: the drinks are made once it is paid. An order a cashier keys in for a table is made at once (BR-43).</summary>
    public bool PayFirst => TableSessionId is not null && CashierId is null && !GuestBillLater;

    /// <summary>
    /// A guest ordered from the table QR code and the table pays the session bill at the counter afterwards, like any other dine-in round: the bar makes the
    /// drinks at once. Stored, never inferred: orders placed before this existed, and every order while the feature is off, stay <see cref="PayFirst"/>.
    /// </summary>
    public bool GuestBillLater { get; private set; }

    /// <summary>Marks a table-QR order (no cashier, in a session) as "pay the session bill later". Called once, when the order is created.</summary>
    public void MarkGuestBillLater()
    {
        if (TableSessionId is null || CashierId is not null)
            throw new ConflictException("Only a guest order placed in a table session can be paid later.", "order.not_guest_table_order");
        GuestBillLater = true;
    }

    /// <summary>
    /// The phone of the guest (no account) who placed this table-QR order. A guest sees only the orders of their own phone; a member sees the
    /// orders linked to them (<see cref="CustomerId"/>). Staff see every order of the table. Null for member, counter and older orders.
    /// </summary>
    public Guid? GuestOwnerId { get; private set; }

    /// <summary>Records which guest phone placed this table-QR order. Called once, when the order is created.</summary>
    public void MarkGuestOwner(Guid guestId)
    {
        if (TableSessionId is null || CustomerId is not null)
            throw new ConflictException("Only a guest order placed in a table session has a guest owner.", "order.not_guest_table_order");
        GuestOwnerId = guestId;
    }

    public bool IsPrinted { get; private set; }

    public int PrintedCount { get; private set; }

    public DateTime? LastPrintedAtUtc { get; private set; }

    private readonly List<OrderItem> _items = [];

    public IReadOnlyCollection<OrderItem> Items => _items.AsReadOnly();

    public decimal OriginalAmount => _items.Sum(i => i.TotalPrice);

    public decimal FinalAmount => Math.Max(0, OriginalAmount - DiscountAmount);

    public decimal TotalAmount => FinalAmount;

    public bool IsPaid => PaymentStatus is PaymentStatus.Paid or PaymentStatus.Refunded;

    /// <summary>Closed without being handed over: cancelled, nobody came for it, or the shop could not make it. Such an order earns nothing and its place and money are given back.</summary>
    public bool IsVoided => Status is OrderStatus.Cancelled or OrderStatus.NoShow or OrderStatus.Unfulfillable;

    /// <summary>How many times the bar made this order again after it was ready.</summary>
    public int RemakeCount { get; private set; }

    /// <summary>
    /// What to show as the refund state. A refund that was paid back while the order was being cancelled can leave the stored value at
    /// RefundPending (the two writes touch different columns and cross each other); money that went back means the refund is done.
    /// </summary>
    public RefundStatus EffectiveRefundStatus =>
        IsVoided && RefundedAmount > 0 && RefundStatus is RefundStatus.RefundPending or RefundStatus.Needed ? RefundStatus.Refunded : RefundStatus;

    protected Order()
    {
    }

    public Order(
        Guid tenantId,
        Guid branchId,
        OrderType type,
        DateTime now,
        Guid? cashierId = null,
        Guid? customerId = null,
        Guid? tableId = null,
        string? tableNumber = null,
        string? deliveryAddress = null,
        PaymentMethod? paymentMethod = null,
        string? note = null)
    {
        Id = Guid.NewGuid();
        TenantId = tenantId;
        OrderCode = $"ORD-{now:yyyyMMdd}-{Guid.NewGuid().ToString()[..6].ToUpperInvariant()}";
        BranchId = branchId;
        CashierId = cashierId;
        CustomerId = customerId;
        Type = type;
        TableId = type == OrderType.DineIn ? tableId : null;
        TableNumber = type == OrderType.DineIn ? tableNumber : null;
        DeliveryAddress = type == OrderType.Delivery ? deliveryAddress : null;
        PaymentMethod = paymentMethod;
        Note = note;
        Status = OrderStatus.Pending;
        PaymentStatus = PaymentStatus.Unpaid;
    }

    /// <summary>A customer's takeaway order for a pickup slot. It must be paid before <paramref name="paymentDueAtUtc"/> or it is released.</summary>
    public void SchedulePickup(DateTime slotStartUtc, DateTime paymentDueAtUtc, string? idempotencyKey, string? requestFingerprint = null)
    {
        if (Type != OrderType.Takeaway)
        {
            throw new BusinessRuleException("order.not_takeaway", "Only a takeaway order has a pickup slot.");
        }

        PickupSlotStartUtc = slotStartUtc;
        PaymentDueAtUtc = paymentDueAtUtc;
        IdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();
        IdempotencyFingerprint = IdempotencyKey is null ? null : requestFingerprint;
    }

    public void AttachToTableSession(Guid tableSessionId) => TableSessionId = tableSessionId;

    public void SetCounterRequestKey(string? key) => IdempotencyKey = key;

    // ------------------------------------------------------------------ items and price
    public void AddItem(Guid productId, string productName, decimal unitPrice, int quantity, string? note = null, IReadOnlyList<OrderLineOption>? options = null)
    {
        if (Status is not (OrderStatus.Pending or OrderStatus.Confirmed))
        {
            throw new BusinessRuleException("order.not_editable", "Items can only be added while the order is pending or confirmed.");
        }

        var chosen = options ?? [];
        var existing = _items.FirstOrDefault(i => i.ProductId == productId && i.Note == note && i.HasSameOptions(chosen.Select(o => o.OptionId)));
        if (existing is not null)
        {
            existing.UpdateQuantity(existing.Quantity + quantity);
        }
        else
        {
            _items.Add(new OrderItem(Id, productId, productName, unitPrice, quantity, note, chosen));
        }
    }

    public void ApplyPromotion(string promoCode, decimal discountAmount)
    {
        if (Status != OrderStatus.Pending)
        {
            throw new BusinessRuleException("order.not_editable", "A promotion can only be applied to a pending order.");
        }

        PromotionCode = promoCode;
        DiscountAmount = Math.Min(Math.Max(0, discountAmount), OriginalAmount);
    }

    public void SetSessionManualDiscount(decimal amount)
    {
        if (PaymentStatus != PaymentStatus.Unpaid || IsVoided || PayFirst || Type != OrderType.DineIn || TableSessionId is null)
            throw new ConflictException("Only unpaid session orders can be discounted.", "discount.order_locked");
        if (!string.IsNullOrWhiteSpace(PromotionCode))
            throw new ConflictException("Manual discount cannot stack with promotions.", "discount.promotion_exists");
        if (amount < 0 || amount > OriginalAmount || decimal.Truncate(amount) != amount)
            throw new ValidationFailedException("amount", "Discount must be whole VND within the order subtotal.");
        DiscountAmount = amount;
    }

    /// <summary>The cashier's manual discount of a takeaway or counter order (percent or whole VND, already turned into VND). 0 removes it.</summary>
    public void SetManualDiscount(decimal amount)
    {
        if (PaymentStatus != PaymentStatus.Unpaid || IsVoided || RefundedAmount > 0
            || Type != OrderType.Takeaway || TableSessionId is not null || PickupSlotStartUtc is not null)
            throw new ConflictException("Only unpaid takeaway and counter orders can be discounted.", "discount.order_locked");
        if (!string.IsNullOrWhiteSpace(PromotionCode))
            throw new ConflictException("Manual discount cannot stack with promotions.", "discount.promotion_exists");
        if (amount < 0 || amount >= OriginalAmount || decimal.Truncate(amount) != amount)
            throw new ValidationFailedException("amount", "Discount must be whole VND and leave a positive amount to pay.");
        DiscountAmount = amount;
    }

    public void SwitchServiceType(OrderType newType, Guid? tableId = null, string? tableNumber = null, string? deliveryAddress = null)
    {
        RequireWholeOrderOperation();
        if (Status == OrderStatus.Completed || IsVoided)
        {
            throw new BusinessRuleException("order.closed", "The service type of a completed or cancelled order cannot change.");
        }

        Type = newType;
        TableId = newType == OrderType.DineIn ? tableId : null;
        TableNumber = newType == OrderType.DineIn ? tableNumber : null;
        DeliveryAddress = newType == OrderType.Delivery ? deliveryAddress : null;
    }

    // ------------------------------------------------------------------ preparation and hand-over
    /// <summary>The bar started making the order.</summary>
    public void MarkAsPreparing()
    {
        if (Status is OrderStatus.Pending or OrderStatus.Confirmed)
        {
            Status = OrderStatus.Preparing;
        }
    }

    /// <summary>The bar finished. Idempotent: a repeated or late message changes nothing.</summary>
    public void MarkAsReady(DateTime now)
    {
        if (Status is OrderStatus.Pending or OrderStatus.Confirmed or OrderStatus.Preparing)
        {
            Status = OrderStatus.Ready;
            ReadyAtUtc = now;
        }
    }

    /// <summary>Staff confirm the customer received the order (SCRUM-61). Completes the order when it is paid; an unpaid dine-in order completes when it is paid.</summary>
    public void Deliver(Guid? by, DateTime now)
    {
        RequireWholeOrderOperation();
        if (IsVoided)
        {
            throw new BusinessRuleException("order.cancelled", "A cancelled order cannot be delivered.");
        }

        if (DeliveredAtUtc is not null)
        {
            throw new ConflictException("This order was already delivered.", "order.already_delivered");
        }

        if (Status != OrderStatus.Ready)
        {
            throw new BusinessRuleException("order.not_ready", $"Only a ready order can be delivered (this one is {Status}).");
        }

        DeliveredAtUtc = now;
        DeliveredBy = by;
        if (IsPaid)
        {
            Complete(now);
        }
    }

    private void Complete(DateTime now)
    {
        Status = OrderStatus.Completed;
        CompletedAtUtc = now;
    }

    // ------------------------------------------------------------------ cancellation (BR-04) and the exception path (FR-30)
    /// <summary>BR-04: an order can only be cancelled while it is not paid.</summary>
    public void CancelOrder(string reason, DateTime now)
    {
        RequireWholeOrderOperation();
        if (IsVoided)
        {
            throw new ConflictException("This order is already cancelled.", "order.already_cancelled");
        }

        if (IsPaid)
        {
            throw new BusinessRuleException("order.paid", "BR-04: a paid order cannot be cancelled this way; ask a manager to handle it as an exception with a refund.");
        }

        if (Status == OrderStatus.Completed)
        {
            throw new BusinessRuleException("order.closed", "A completed order cannot be cancelled.");
        }

        Cancel(reason, now);
    }

    /// <summary>
    /// Reduce lines of an unpaid, unaccepted whole-order ticket. Each entry cancels part of one line, or the whole line
    /// (the line is then removed; the operation's before/after snapshots keep the history). At least one unit must remain on
    /// the order, otherwise the caller must use <see cref="CancelOrder"/>.
    /// </summary>
    public void CancelLines(IReadOnlyCollection<(Guid ItemId, int Quantity)> lines)
    {
        RequireWholeOrderOperation();
        if (IsVoided) throw new ConflictException("This order is already cancelled.", "order.already_cancelled");
        if (IsPaid) throw new BusinessRuleException("order.paid", "A paid order cannot be reduced this way.");
        if (Status is not (OrderStatus.Pending or OrderStatus.Confirmed))
            throw new BusinessRuleException("order.not_editable", "Items can only be reduced while the order is pending or confirmed.");
        if (lines.Count == 0 || lines.Select(l => l.ItemId).Distinct().Count() != lines.Count)
            throw new ConflictException("Choose each line once.", "order.cancel_lines_invalid");
        foreach (var (itemId, quantity) in lines)
        {
            var item = _items.FirstOrDefault(i => i.Id == itemId)
                ?? throw new ConflictException("The order has no such line.", "order.cancel_lines_invalid");
            if (quantity <= 0 || quantity > item.Quantity)
                throw new ConflictException("Cancel between one unit and the whole line.", "order.cancel_lines_invalid");
        }

        if (_items.Sum(i => i.Quantity) - lines.Sum(l => l.Quantity) <= 0)
            throw new ConflictException("Nothing would remain; cancel the whole order instead.", "order.cancel_all_lines_use_order_cancel");
        foreach (var (itemId, quantity) in lines)
        {
            var item = _items.First(i => i.Id == itemId);
            if (quantity == item.Quantity) _items.Remove(item);
            else item.CancelQuantity(quantity);
        }
    }

    /// <summary>
    /// Takes some units of already served lines out of this order into a NEW order for another table ("tách món"): the new order keeps the
    /// prices, options and notes, and the status and times of this one, so it is served and unpaid like this one. Money is conserved: what
    /// leaves this order is what the new order holds. The caller moves a whole order instead when every line leaves.
    /// </summary>
    public Order SplitOffServed(IReadOnlyCollection<(Guid ItemId, int Quantity)> lines, Guid tableSessionId, Guid tableId, string tableCode, DateTime now)
    {
        RequireWholeOrderOperation();
        if (IsVoided || IsPaid || DeliveredAtUtc is null || RefundedAmount > 0 || RemakeCount != 0)
            throw new ConflictException("Only a served, unpaid order can be split.", "split.not_served");
        if (!string.IsNullOrWhiteSpace(PromotionCode) || DiscountAmount > 0)
            throw new ConflictException("An order with a discount cannot be split.", "split.order_discount");
        if (lines.Count == 0 || lines.Select(l => l.ItemId).Distinct().Count() != lines.Count)
            throw new ConflictException("Choose each line once.", "split.lines_invalid");
        foreach (var (itemId, quantity) in lines)
        {
            var item = _items.FirstOrDefault(i => i.Id == itemId) ?? throw new ConflictException("The order has no such line.", "split.lines_invalid");
            if (quantity <= 0 || quantity > item.Quantity) throw new ConflictException("Move between one unit and the whole line.", "split.lines_invalid");
        }
        if (_items.Sum(i => i.Quantity) - lines.Sum(l => l.Quantity) <= 0)
            throw new ConflictException("Nothing would remain; move the whole order instead.", "split.whole_order");

        var copy = new Order(TenantId, BranchId, Type, now, CashierId, CustomerId, tableId, tableCode, null, PaymentMethod, Note);
        copy.AttachToTableSession(tableSessionId);
        copy.GuestBillLater = GuestBillLater;
        copy.GuestOwnerId = GuestOwnerId;
        copy.Status = Status;
        copy.ReadyAtUtc = ReadyAtUtc;
        copy.DeliveredAtUtc = DeliveredAtUtc;
        copy.DeliveredBy = DeliveredBy;
        foreach (var (itemId, quantity) in lines)
        {
            var item = _items.First(i => i.Id == itemId);
            copy._items.Add(new OrderItem(copy.Id, item.ProductId, item.ProductName, item.UnitPrice, quantity, item.Note,
                item.Options.Select(o => new OrderLineOption(o.OptionId, o.GroupName, o.Name, o.PriceDelta))));
            if (quantity == item.Quantity) _items.Remove(item); else item.SplitQuantity(quantity);
        }
        return copy;
    }

    /// <summary>A manager cancels a paid order. The money goes back through a refund request that is tracked as <see cref="RefundStatus"/>.</summary>
    public void CancelPaidOrderAsException(string reason, Guid? by, DateTime now)
    {
        if (IsVoided)
        {
            throw new ConflictException("This order is already cancelled.", "order.already_cancelled");
        }

        if (!IsPaid)
        {
            throw new BusinessRuleException("order.not_paid", "Only a paid order is handled as an exception.");
        }

        Cancel(reason, now);
        ExceptionBy = by;
        // The refund can be paid back before this order is saved as cancelled (the refund event is fast): then it is already done.
        RefundStatus = RefundedAmount > 0 ? RefundStatus.Refunded : RefundStatus.RefundPending;
    }

    /// <summary>
    /// The customer cancels their own order (BR-24). Allowed only before the bar starts it, and for a pickup order before the slot is locked
    /// (<paramref name="slotLockedAtUtc"/> = slot start minus the cut-off). An unpaid order is simply cancelled; a paid one is cancelled and the
    /// money goes back through a refund that follows the brand policy. Returns true when the order had been paid.
    /// </summary>
    public void EnsureCustomerCanCancel(DateTime now, DateTime? slotLockedAtUtc)
    {
        if (IsVoided)
        {
            throw new ConflictException("This order is already cancelled.", "order.already_cancelled");
        }

        if (Status is not (OrderStatus.Pending or OrderStatus.Confirmed))
        {
            throw new BusinessRuleException("order.cannot_cancel_now", "The bar already started this order, so it can no longer be cancelled. Please ask the staff.");
        }

        if (slotLockedAtUtc is not null && now >= slotLockedAtUtc)
        {
            throw new BusinessRuleException("order.pickup_locked", "BR-24: this pickup slot is locked and the order can no longer be cancelled. Please ask the staff.");
        }
    }

    /// <summary>Cancels after <see cref="EnsureCustomerCanCancel"/> passed. Returns true when the order had been paid (a refund follows).</summary>
    public bool CancelByCustomer(string reason, DateTime now, DateTime? slotLockedAtUtc)
    {
        EnsureCustomerCanCancel(now, slotLockedAtUtc);
        var wasPaid = IsPaid;
        Cancel(reason, now);
        if (wasPaid)
        {
            RefundStatus = RefundedAmount > 0 ? RefundStatus.Refunded : RefundStatus.RefundPending;
        }

        return wasPaid;
    }

    /// <summary>The order was never saved (for example the slot filled up first): marks it cancelled so the voucher it used can be given back.</summary>
    public Order AbandonBeforeSave(string reason, DateTime now)
    {
        Cancel(reason, now);
        return this;
    }

    /// <summary>A pickup order that was not paid in time is released. Returns false when it no longer applies.</summary>
    public bool ReleaseIfPaymentOverdue(DateTime now)
    {
        if (PaymentDueAtUtc is null || now < PaymentDueAtUtc || IsPaid || IsVoided || Status == OrderStatus.Completed)
        {
            return false;
        }

        Cancel("Not paid in time.", now);
        return true;
    }

    // ------------------------------------------------------------------ no-show, unfulfillable, remake
    /// <summary>A no-show can be recorded when the order is not closed or handed over and the waiting time of the brand policy has passed.</summary>
    public void EnsureCanBeMarkedNoShow(DateTime now, DateTime dueAtUtc)
    {
        if (IsVoided)
        {
            throw new ConflictException("This order is already closed.", "order.already_cancelled");
        }

        if (Status == OrderStatus.Completed || DeliveredAtUtc is not null)
        {
            throw new BusinessRuleException("order.closed", "This order was already handed over.");
        }

        if (now < dueAtUtc)
        {
            throw new BusinessRuleException("order.no_show_too_early", $"A no-show can be recorded from {dueAtUtc:HH:mm} UTC, after the waiting time of the brand policy.");
        }
    }

    /// <summary>Nobody came for the order. <paramref name="refundRequested"/> is false when the brand policy gives nothing back.</summary>
    public void MarkNoShow(string reason, DateTime now, bool refundRequested) =>
        Void(OrderStatus.NoShow, $"No-show: {reason.Trim()}", now, refundRequested);

    /// <summary>The shop can only give up an order the bar has not finished.</summary>
    public void EnsureCanBeMarkedUnfulfillable()
    {
        if (IsVoided)
        {
            throw new ConflictException("This order is already closed.", "order.already_cancelled");
        }

        if (Status is OrderStatus.Ready or OrderStatus.Completed || DeliveredAtUtc is not null)
        {
            throw new BusinessRuleException("order.cannot_be_unfulfillable", "The order is already made or handed over; use the complaint path instead.");
        }
    }

    /// <summary>The shop could not make the order. A paid order is refunded in full (<paramref name="refundRequested"/>).</summary>
    public void MarkUnfulfillable(string reason, DateTime now, bool refundRequested)
    {
        EnsureCanBeMarkedUnfulfillable();
        Void(OrderStatus.Unfulfillable, $"Unfulfillable: {reason.Trim()}", now, refundRequested);
    }

    private void Void(OrderStatus status, string reason, DateTime now, bool refundRequested)
    {
        Status = status;
        CancelledReason = reason.Length <= 300 ? reason : reason[..300];
        CancelledAtUtc = now;
        // The refund can be paid back before this order is saved as closed (the refund event is fast): then it is already done.
        RefundStatus = refundRequested && IsPaid ? (RefundedAmount > 0 ? RefundStatus.Refunded : RefundStatus.RefundPending) : RefundStatus.None;
    }

    /// <summary>The bar made the ready order again: it is being prepared once more. Idempotent per remake count.</summary>
    public void ApplyRemake(int remakeCount)
    {
        if (remakeCount <= RemakeCount)
        {
            return;
        }

        RemakeCount = remakeCount;
        if (Status == OrderStatus.Ready && DeliveredAtUtc is null)
        {
            Status = OrderStatus.Preparing;
            ReadyAtUtc = null;
        }
    }

    private void Cancel(string reason, DateTime now)
    {
        Status = OrderStatus.Cancelled;
        CancelledReason = string.IsNullOrWhiteSpace(reason) ? "Cancelled at the counter." : reason.Trim();
        CancelledAtUtc = now;
    }

    // ------------------------------------------------------------------ what the Payment service reports
    /// <summary>Payment confirmed the money. Idempotent. When the order was already cancelled the money has to be returned.</summary>
    public void MarkAsPaid(PaymentMethod method, string provider, Guid paymentId, DateTime paidAt)
    {
        if (IsPaid)
        {
            return;
        }

        PaymentStatus = PaymentStatus.Paid;
        PaymentMethod = method;
        PaymentProvider = provider;
        PaymentId = paymentId;
        PaidAtUtc = paidAt;

        if (IsVoided)
        {
            RefundStatus = RefundStatus.Needed;
        }
        else if (Status == OrderStatus.Pending)
        {
            Status = OrderStatus.Confirmed;
        }
        else if (Status == OrderStatus.Ready && DeliveredAtUtc is not null)
        {
            Complete(paidAt);
        }
    }

    /// <summary>Payment paid money back. A full refund also marks the order as refunded.</summary>
    public void ApplyRefund(decimal totalRefunded)
    {
        RefundedAmount = Math.Max(RefundedAmount, totalRefunded);
        if (RefundedAmount >= FinalAmount && FinalAmount > 0)
        {
            PaymentStatus = PaymentStatus.Refunded;
        }

        if (IsVoided)
        {
            RefundStatus = RefundStatus.Refunded;
        }
    }

    /// <summary>Payment refused or failed to pay the refund back.</summary>
    public void RefundFailed()
    {
        if (IsVoided && RefundStatus is RefundStatus.RefundPending or RefundStatus.Needed)
        {
            RefundStatus = RefundStatus.RefundFailed;
        }
    }

    /// <summary>Payment expired for an unpaid online order (BR-25): the order is released.</summary>
    public bool CancelBecausePaymentTimedOut(DateTime now)
    {
        if (IsPaid || IsVoided || Status == OrderStatus.Completed)
        {
            return false;
        }

        Cancel("Not paid in time.", now);
        return true;
    }

    public void MarkAsPrinted(DateTime now)
    {
        IsPrinted = true;
        PrintedCount++;
        LastPrintedAtUtc = now;
    }
}
