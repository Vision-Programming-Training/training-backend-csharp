using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TrainingBackend.Data;
using TrainingBackend.Dtos;
using TrainingBackend.Entities;
using TrainingBackend.Exceptions;
using TrainingBackend.Repositories;
using TrainingBackend.Services;
using Xunit;

namespace TrainingBackend.Tests;

public class OrderServiceTests
{
    // テストごとに独立したインメモリ DB を用意する
    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static AppDbContext SeededContext()
    {
        var db = CreateContext();

        db.Products.AddRange(
            new Product { Id = 1, Name = "ノート", Price = 300m, Stock = 50 },
            new Product { Id = 2, Name = "マグカップ", Price = 1200m, Stock = 20 },
            new Product { Id = 3, Name = "ステッカー", Price = 200m, Stock = 0 }); // 在庫切れ

        db.Coupons.AddRange(
            new Coupon { Id = 1, Code = "WELCOME500", DiscountType = DiscountType.FixedAmount, DiscountValue = 500m },
            new Coupon { Id = 2, Code = "SALE10", DiscountType = DiscountType.Percentage, DiscountValue = 10m });

        db.SaveChanges();
        return db;
    }

    private static OrderService CreateService(AppDbContext db)
    {
        return new OrderService(
            new OrderRepository(db),
            new ProductRepository(db),
            new PricingService());
    }

    [Fact]
    public async Task CreateAsync_creates_order_decrements_stock_and_computes_total()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        var request = new CreateOrderRequest
        {
            Items = new()
            {
                new CreateOrderItemRequest { ProductId = 1, Quantity = 2 }, // ノート x2 = 600
                new CreateOrderItemRequest { ProductId = 2, Quantity = 1 }  // マグカップ x1 = 1200
            }
        };

        var result = await service.CreateAsync(request);

        Assert.Equal("Confirmed", result.Status);
        Assert.Equal(2480m, result.TotalAmount); // 1800 * 1.10 + 送料 500
        Assert.Equal(2, result.Items.Count);

        // 在庫が引かれている
        Assert.Equal(48, (await db.Products.FindAsync(1))!.Stock);
        Assert.Equal(19, (await db.Products.FindAsync(2))!.Stock);

        // 単価スナップショットと商品名が入っている
        var noteLine = result.Items.Single(i => i.ProductId == 1);
        Assert.Equal("ノート", noteLine.ProductName);
        Assert.Equal(300m, noteLine.UnitPrice);
        Assert.Equal(600m, noteLine.LineTotal);
    }

    [Fact]
    public async Task CreateAsync_succeeds_when_quantity_equals_stock()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        var request = new CreateOrderRequest
        {
            Items = new()
            {
                new CreateOrderItemRequest { ProductId = 1, Quantity = 50 }, // ノートを数量ピッタリ
            }
        };

        var result = await service.CreateAsync(request);

        // 在庫が0になるまで引かれている
        Assert.Equal(0, (await db.Products.FindAsync(1))!.Stock);

        // 注文明細が除外されていない
        Assert.Equal(1, result?.Items.Count);

    }

    [Fact]
    public async Task CreateAsync_applies_coupon()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        var request = new CreateOrderRequest
        {
            Items = new() { new CreateOrderItemRequest { ProductId = 2, Quantity = 1 } }, // 1200
            CouponCode = "WELCOME500"
        };

        var result = await service.CreateAsync(request);

        Assert.Equal("WELCOME500", result.CouponCode);
        Assert.Equal(1270m, result.TotalAmount); // (1200 - 500) * 1.10 + 送料 500
    }

    [Fact]
    public async Task CreateAsync_throws_when_stock_is_insufficient()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        var request = new CreateOrderRequest
        {
            Items = new() { new CreateOrderItemRequest { ProductId = 3, Quantity = 1 } } // 在庫 0
        };

        await Assert.ThrowsAsync<BusinessRuleException>(() => service.CreateAsync(request));

        // 失敗時に在庫が変わっていないこと
        Assert.Equal(0, (await db.Products.FindAsync(3))!.Stock);
    }

    [Fact]
    public async Task CreateAsync_throws_NotFound_when_product_does_not_exist()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        var request = new CreateOrderRequest
        {
            Items = new() { new CreateOrderItemRequest { ProductId = 999, Quantity = 1 } }
        };

        await Assert.ThrowsAsync<NotFoundException>(() => service.CreateAsync(request));
    }

    [Fact]
    public async Task CreateAsync_throws_when_coupon_is_invalid()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        var request = new CreateOrderRequest
        {
            Items = new() { new CreateOrderItemRequest { ProductId = 1, Quantity = 1 } },
            CouponCode = "NOPE"
        };

        await Assert.ThrowsAsync<BusinessRuleException>(() => service.CreateAsync(request));
    }

    [Fact]
    public async Task CancelAsync_restores_stock_and_sets_status_cancelled()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        var created = await service.CreateAsync(new CreateOrderRequest
        {
            Items = new() { new CreateOrderItemRequest { ProductId = 1, Quantity = 5 } }
        });
        Assert.Equal(45, (await db.Products.FindAsync(1))!.Stock);

        var cancelled = await service.CancelAsync(created.Id);

        Assert.Equal("Cancelled", cancelled.Status);
        Assert.Equal(50, (await db.Products.FindAsync(1))!.Stock); // 在庫が戻っている
    }

    [Fact]
    public async Task CancelAsync_throws_when_already_cancelled()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        var created = await service.CreateAsync(new CreateOrderRequest
        {
            Items = new() { new CreateOrderItemRequest { ProductId = 1, Quantity = 1 } }
        });
        await service.CancelAsync(created.Id);

        await Assert.ThrowsAsync<BusinessRuleException>(() => service.CancelAsync(created.Id));
    }

    [Fact]
    public async Task CancelAsync_throws_NotFound_for_unknown_order()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        await Assert.ThrowsAsync<NotFoundException>(() => service.CancelAsync(12345));
    }

    [Fact]
    public async Task GetByIdAsync_throws_NotFound_for_unknown_order()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        await Assert.ThrowsAsync<NotFoundException>(() => service.GetByIdAsync(12345));
    }

    [Fact]
    public async Task GetAllAsync_returns_orders_newest_first()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        var first = await service.CreateAsync(new CreateOrderRequest
        {
            Items = new() { new CreateOrderItemRequest { ProductId = 1, Quantity = 1 } }
        });
        await Task.Delay(50); // DateTime.UtcNow の分解能（約 15ms）を確実に超える
        var second = await service.CreateAsync(new CreateOrderRequest
        {
            Items = new() { new CreateOrderItemRequest { ProductId = 2, Quantity = 1 } }
        });

        var all = await service.GetAllAsync();

        Assert.Equal(2, all.Count);
        Assert.Equal(second.Id, all[0].Id); // CreatedAt 降順
        Assert.Equal(first.Id, all[1].Id);
    }

    [Fact]
    public async Task Order_keeps_unit_price_even_after_product_price_changes()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        // ノート(¥300) を 2 個注文して確定する
        var created = await service.CreateAsync(new CreateOrderRequest
        {
            Items = new() { new CreateOrderItemRequest { ProductId = 1, Quantity = 2 } }
        });

        // 確定時点の単価・小計（スナップショット）を控えておく
        var orderedLine = created.Items.Single(i => i.ProductId == 1);
        Assert.Equal(300m, orderedLine.UnitPrice);
        Assert.Equal(600m, orderedLine.LineTotal);

        // あとから商品マスタの価格を値上げする（管理画面での価格変更に相当）
        var product = await db.Products.FindAsync(1);
        product!.Price = 800m;
        await db.SaveChangesAsync();

        // 過去の確定済み注文を開き直しても、明細は注文時点の単価・小計のまま
        var fetched = await service.GetByIdAsync(created.Id);
        var historyLine = fetched.Items.Single(i => i.ProductId == 1);
        Assert.Equal(300m, historyLine.UnitPrice);              // 現在価格 800 に引きずられない
        Assert.Equal(600m, historyLine.LineTotal);             // 小計も不変
        Assert.Equal(created.TotalAmount, fetched.TotalAmount); // 税込合計も不変
    }

    [Fact]
    public async Task CreateAsync_saves_shippingfee_for_subtotal_under_5000()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        var request = new CreateOrderRequest
        {
            Items = new()
            {
                new CreateOrderItemRequest { ProductId = 1, Quantity = 2 }, // ノート x2 = 600
                new CreateOrderItemRequest { ProductId = 2, Quantity = 1 } // マグカップ x1 = 1200
            }
        };

        var result = await service.CreateAsync(request);

        Assert.Equal(500m, (await db.Orders.FindAsync(result.Id))!.ShippingFee); // DBに保存された送料
        Assert.Equal(2480m, (await db.Orders.FindAsync(result.Id))!.TotalAmount); // DBに保存された合計金額
    }

    [Fact]
    public async Task CreateAsync_saves_Shippingfee_when_subtotal_is_over_5000_before_coupon()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        var request = new CreateOrderRequest
        {
            Items = new()
            {
                new CreateOrderItemRequest { ProductId = 1, Quantity = 17 } // ノート x17 = 5100
            },
            CouponCode = "SALE10" //  5100 - 510 = 4590
        };

        var result = await service.CreateAsync(request);

        Assert.Equal(0m, (await db.Orders.FindAsync(result.Id))!.ShippingFee); // クーポン適用前の金額5000円以上 → 送料0円
        Assert.Equal(5049m, (await db.Orders.FindAsync(result.Id))!.TotalAmount); // 4590 * 1.10 = 5049
    }

    [Fact]
    public async Task Order_keeps_shippingfee_and_total_after_product_price_changes()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        // ノート(\300)を10個注文して確定する
        var created = await service.CreateAsync(new CreateOrderRequest
        {
            Items = new() { new CreateOrderItemRequest { ProductId = 1, Quantity = 10 } }
        });

        // 確定時点の値を確認
        var orderedLine = created.Items.Single(i => i.ProductId == 1);
        Assert.Equal(3000m, orderedLine.LineTotal);
        Assert.Equal(500m, created.ShippingFee);
        Assert.Equal(3800m, created.TotalAmount);

        // あとから商品マスタの価格を値上げする(300円→600円)
        var product = await db.Products.FindAsync(1);
        product!.Price = 600m;
        await db.SaveChangesAsync();

        // 注文履歴を再取得.注文時点が維持されているか
        var fetched = await service.GetByIdAsync(created.Id);
        var historyLine = fetched.Items.Single(i => i.ProductId == 1);
        Assert.Equal(300m, historyLine.UnitPrice);
        Assert.Equal(3000m, historyLine.LineTotal);
        Assert.Equal(500m, fetched.ShippingFee);
        Assert.Equal(3800m, fetched.TotalAmount);
    }

    [Fact]
    public async Task CancelAsync_keeps_shippingfee_and_total_unchanged()
    {
        using var db = SeededContext();
        var service = CreateService(db);

        var created = await service.CreateAsync(new CreateOrderRequest
            {
                 Items = new() { new CreateOrderItemRequest { ProductId = 1, Quantity = 2 } }
            });

        var originalShippingFee = created.ShippingFee;
        var originalTotalAmount = created.TotalAmount;

        // 注文をキャンセル
        await service.CancelAsync(created.Id);

        // 注文履歴を再取得
        var fetched = await service.GetByIdAsync(created.Id);

        // キャンセル後も送料と合計が変わらないか
        Assert.Equal("Cancelled", fetched.Status);
        Assert.Equal(originalShippingFee, fetched.ShippingFee);
        Assert.Equal(originalTotalAmount, fetched.TotalAmount);
    }
}
