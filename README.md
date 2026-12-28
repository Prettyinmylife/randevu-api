# randevu-api

Berber, diyetisyen, servis gibi randevuyla çalışan işler için randevu servisi. Boş saatleri hesaplar, randevu
alır, iptal eder ve aynı saate iki kişinin yazılmasını veritabanı düzeyinde engeller.

C#, ASP.NET Core (.NET 10), EF Core, PostgreSQL.

## Aynı saate iki randevu

İki müşteri aynı anda "10:00" derse ikisi de saati boş görür ve ikisi de yazılır. Kontrolü koda koymak yetmez,
çünkü kontrol ile kayıt arasında başka bir istek araya girebilir. Burada iki önlem var:

1. PostgreSQL'deki dışlama kısıtı, aynı uzmanın çakışan iki randevusunu hiçbir yoldan kabul etmez:

   ```sql
   EXCLUDE USING gist (provider_id WITH =, tstzrange(starts_at, ends_at) WITH &&)
   WHERE (status = 'Booked')
   ```

2. Randevu alınırken uzmanın satırı kilitlenir (`SELECT … FOR UPDATE`), aynı uzmana gelen istekler sıraya girer.

Testlerden biri aynı saate aynı anda 50 istek gönderir; biri randevuyu alır, 49'u `409` döner. İki önlem de
çıkarılınca aynı testin bir denemesinde 17 randevu yazıldı. Yalnız kilit çıkarılınca çift randevu olmadı ama istekler birbirini
bekleyip PostgreSQL'in kilitlenme (deadlock) hatasına düştü; kilit bunun için var.

## Çalıştırma

Docker gerekir.

```
cp .env.example .env        # ilk üç değeri doldur
docker compose up --build
```

Servis `http://localhost:8080` adresinde açılır, uçların listesi `/openapi/v1.json` adresindedir.

## Uçlar

| İstek | Ne yapar |
| --- | --- |
| `GET /providers/{id}/slots?serviceId=…&date=2027-01-04` | o günün boş saatleri |
| `POST /appointments` | randevu alır, iptal anahtarını döner |
| `PUT /appointments/{id}` | `X-Cancel-Token` başlığıyla başka saate taşır |
| `DELETE /appointments/{id}` | `X-Cancel-Token` başlığıyla iptal eder |
| `POST /management/providers` | uzman ekler |
| `POST /management/providers/{id}/services` | hizmet ve süresini ekler |
| `PUT /management/providers/{id}/hours` | haftalık çalışma saatlerini yazar |
| `POST /management/providers/{id}/time-off` | izin ekler |
| `GET /management/providers/{id}/appointments?date=…` | günün randevuları |

`/management` altındakiler `X-Api-Key` ister.

```
curl localhost:8080/management/providers -H "X-Api-Key: $API_KEY" --json '{"name":"Ali Usta"}'
curl localhost:8080/management/providers/$UZMAN/services -H "X-Api-Key: $API_KEY" \
  --json '{"name":"Tamir","durationMinutes":30}'
curl -X PUT localhost:8080/management/providers/$UZMAN/hours -H "X-Api-Key: $API_KEY" \
  --json '[{"day":"Monday","start":"09:00","end":"12:00"},{"day":"Monday","start":"13:00","end":"17:00"}]'
curl localhost:8080/appointments -H "Idempotency-Key: istek-0001" \
  --json '{"providerId":"'$UZMAN'","serviceId":"'$HIZMET'","startsAt":"2027-01-04T10:00:00+03:00","customerName":"Deniz","customerPhone":"0555 000 00 00"}'
```

## Bilinmesi gerekenler

- Yanıt gelmediği için tekrar gönderilen istek, aynı `Idempotency-Key` ile aynı randevuyu döner. Aynı anahtar
  başka bir randevu için kullanılırsa istek reddedilir.
- Taşıma tek işlemdir: yeni saat doluysa ya da verilmiyorsa randevu eski saatinde kalır.
- İptal anahtarı randevu numarasından HMAC ile üretilir, veritabanında tutulmaz.
- Saatler UTC saklanır, çalışma saatleri ve yanıtlar Türkiye saatindedir.
- Randevular 15 dakikada bir başlar ve en çok 90 gün sonrasına alınır.
- Bir adres dakikada en çok 60 okuma, 10 randevu alma/taşıma/iptal isteği gönderebilir; sonrası `429` ve
  `Retry-After` döner. Sayılar `RateLimit__ReadsPerMinute` ve `RateLimit__WritesPerMinute` ile değişir.
- Servis bir ters vekilin arkasındaysa `TRUSTED_PROXY` yazılmalı, yoksa bütün müşteriler tek adres sayılır.
  `X-Forwarded-For` yalnız o adresten gelince dikkate alınır; herkesten kabul edilse sınır başlıkla aşılırdı.
- Sınır bellekte tutulur, yani servisin her kopyası ayrı sayar.
- Servis tek işletme içindir ve telefonu SMS ile doğrulamaz.

## Testler

Testler gerçek PostgreSQL üzerinde çalışır (Testcontainers), bu yüzden Docker açık olmalı.

```
dotnet test
```

## Lisans

MIT
