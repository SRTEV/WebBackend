-- Migracja: klucz urządzenia pojazdu do dwustronnego uwierzytelniania telemetrii (HMAC-SHA256).
-- Projekt jest database-first (bez migracji EF), dlatego zmiana schematu jest w postaci skryptu SQL.
-- Model EF (Models/Vehicle.cs, Models/AppDbContext.cs) odpowiada stanowi po tej migracji.
--
-- Device_key_hash: skrót SHA-256 (hex, 64 znaki) klucza urządzenia. Sam klucz NIE jest przechowywany:
--                  serwer wyprowadza go z seeda (DeviceKey__Seed w .env) oraz ID i wersji pojazdu.
-- Key_version:     wersja klucza; każde wygenerowanie nowego klucza zwiększa ją o 1 i unieważnia poprzedni.

ALTER TABLE Vehicle
    ADD COLUMN Device_key_hash CHAR(64) NULL,
    ADD COLUMN Key_version INT NOT NULL DEFAULT 0;

-- UWAGA: istniejące pojazdy nie mają jeszcze klucza, więc ich telemetria będzie odrzucana (401),
-- dopóki administrator nie wygeneruje dla nich klucza: POST /api/Vehicle/device-key/{id} (zob. TransportApi.http).
