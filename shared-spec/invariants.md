
# Invariants

- A uniquely numbered ticket is never sold to more than one person.
- Ticket numbers are unique within an event session.
- The combined number of sold and reserved tickets never exceeds event capacity.
- Expired reservations return their tickets to the available inventory.
- A payment for an expired reservation never confirms it.
- Confirmed tickets never return to inventory due to reservation expiration.
- Repeating the same payment request does not charge the customer twice (idempotency).
- A successful payment produces exactly one confirmation, including when the request is retried.
- An order for N tickets is fulfilled with either all N tickets or none.