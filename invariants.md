
# Invariants

- A uniquely numbered ticket is never sold to more than one person.
- The combined number of sold and reserved tickets never exceeds event capacity.
- Expired reservations return their tickets to the available inventory.
- Repeating the same payment request does not charge the customer twice (idempotency).
- An order for N tickets is fulfilled with either all N tickets or none.