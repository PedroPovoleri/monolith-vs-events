# Test Scenarios

## Successful Reservation

1. A customer selects an available event session.
2. The customer requests a quantity covered by the available inventory.
3. The system reserves the tickets.
4. Payment succeeds.
5. The reservation is confirmed and the tickets become sold.

## Insufficient Inventory

1. A customer requests more tickets than are currently available.
2. The system rejects the complete order.
3. No tickets are reserved.
4. Existing reservations and sales remain unchanged.

## Reservation Expiration

1. A customer reserves one or more tickets.
2. The reservation reaches its configured expiration time without successful payment.
3. The system expires the reservation.
4. All reserved tickets return to the available inventory.

## Race for the Last Ticket

1. Multiple customers concurrently attempt to reserve the final available ticket.
2. The system processes the requests atomically.
3. Exactly one request succeeds.
4. The remaining requests are rejected because no inventory remains.