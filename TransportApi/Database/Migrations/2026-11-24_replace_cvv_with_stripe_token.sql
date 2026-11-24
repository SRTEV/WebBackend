-- Migracja: usunięcie kodu CVV z bazy (PCI DSS v4.0, wymóg 3.3.1)
-- i zastąpienie go tokenami Stripe (identyfikator klienta i metody płatności).
-- Projekt jest database-first (bez migracji EF), dlatego zmiana schematu jest w postaci skryptu SQL.
-- Model EF (Models/Card.cs, Models/AppDbContext.cs) odpowiada stanowi po tej migracji.

-- 1. Kopia zapasowa (usuń ją po weryfikacji: DROP TABLE Card_backup;)
CREATE TABLE Card_backup AS SELECT * FROM Card;

-- 2. Wyczyszczenie zapisanych wartości CVV
UPDATE Card SET CVV_code = NULL;

-- 3. Usunięcie kolumny CVV i dodanie kolumn na tokeny Stripe
ALTER TABLE Card
    DROP COLUMN CVV_code,
    ADD COLUMN Stripe_customer_id VARCHAR(255) NULL,
    ADD COLUMN Stripe_payment_method_id VARCHAR(255) NULL;

-- 4. Kopia zawiera dawne wartości CVV, więc po sprawdzeniu migracji trzeba ją usunąć:
-- DROP TABLE Card_backup;
