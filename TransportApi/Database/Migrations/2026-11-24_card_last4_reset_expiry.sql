-- Migracja: poprawki bezpieczeństwa (24.11.2026)
-- Projekt jest database-first, więc zmiana schematu jest w postaci skryptu SQL.
-- Model EF (Models/Card.cs, Models/AppDbContext.cs) odpowiada stanowi po tej migracji.
-- Uruchom PRZED startem nowej wersji backendu. Zalecana kopia bazy przed uruchomieniem (mysqldump).

-- ===== 1. Karta: zamiast pełnego numeru (PAN) tylko 4 ostatnie cyfry + odcisk karty ze Stripe =====
ALTER TABLE Card
    ADD COLUMN card_last4 VARCHAR(4) NULL,
    ADD COLUMN Stripe_card_fingerprint VARCHAR(255) NULL;

UPDATE Card
SET card_last4 = RIGHT(card_number, 4)
WHERE card_number IS NOT NULL;

-- Usunięcie pełnego numeru karty (razem z unikalnym indeksem card_number)
ALTER TABLE Card
    DROP COLUMN card_number;

-- Ta sama karta (ten sam odcisk Stripe) może istnieć w bazie tylko raz — „karta rodzinna”
ALTER TABLE Card
    ADD UNIQUE INDEX Stripe_card_fingerprint (Stripe_card_fingerprint);

-- Odcisk dla kart dodanych wcześniej uzupełnia backend przy pierwszym dopasowaniu (CardController.FindCardByFingerprintAsync).

-- ===== 2. Reset hasła =====
-- Bez zmian w schemacie: termin ważności (15 min) jest zapisany w samym tokenie (podpisany JWT, claim exp).
-- Token jest dłuższy niż GUID, ale mieści się w istniejącej kolumnie Reset_link (VARCHAR(500)).
-- Stare tokeny (GUID) i tak przestają działać, bo nie przejdą weryfikacji podpisu.

-- ===== 3. (Osobno, po sprawdzeniu) Kopia z poprzedniej migracji =====
-- Tabela Card_backup zawiera dawne pełne numery kart i kody CVV. Po sprawdzeniu, że wszystko działa, usuń ją:
-- DROP TABLE Card_backup;
