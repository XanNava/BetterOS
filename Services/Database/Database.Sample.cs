using System.Globalization;

namespace Alexander.Services.Database;

// A small shop - Suppliers, Products, Customers, Orders, OrderItems - to try
// the database panel on (the same every time). Orders point at Customers,
// OrderItems at Orders and Products, Products at Suppliers: a chain of four
// links, which is what the panel's relation fan has something to show for.
public static class DbSample {
	public static DbDatabase Build(string name) {
		var db = new DbDatabase { Name = name };
		var random = new Random(42);

		DbEngine.CreateTable(db, "Suppliers", [
			new DbColumn { Name = "name", Required = true },
			new DbColumn { Name = "country" },
			new DbColumn { Name = "rating", Type = ColumnType.Integer }
		]);

		DbEngine.CreateTable(db, "Customers", [
			new DbColumn { Name = "name", Required = true },
			new DbColumn { Name = "email", Unique = true },
			new DbColumn { Name = "city" },
			new DbColumn { Name = "joined", Type = ColumnType.Date },
			new DbColumn { Name = "vip", Type = ColumnType.Boolean }
		]);

		DbEngine.CreateTable(db, "Products", [
			new DbColumn { Name = "name", Required = true },
			new DbColumn { Name = "category" },
			new DbColumn { Name = "price", Type = ColumnType.Number },
			new DbColumn { Name = "in_stock", Type = ColumnType.Boolean },
			new DbColumn { Name = "supplier_id", References = "Suppliers" }
		]);

		DbEngine.CreateTable(db, "Orders", [
			new DbColumn { Name = "customer_id", References = "Customers", Required = true },
			new DbColumn { Name = "ordered", Type = ColumnType.Date },
			new DbColumn { Name = "status" }
		]);

		DbEngine.CreateTable(db, "OrderItems", [
			new DbColumn { Name = "order_id", References = "Orders", Required = true },
			new DbColumn { Name = "product_id", References = "Products", Required = true },
			new DbColumn { Name = "quantity", Type = ColumnType.Integer }
		]);

		var suppliers = new (string Name, string Country)[] {
			("Northwind Traders", "UK"), ("Fabrikam Supply", "USA"), ("Contoso Wholesale", "Canada"),
			("Tailspin Imports", "Germany"), ("Litware Goods", "Japan")
		};

		foreach (var (supplier, country) in suppliers) {
			Add(db, "Suppliers", ("name", supplier), ("country", country), ("rating", random.Next(2, 6)));
		}

		var firstNames = new[] { "Ann", "Ben", "Cara", "Dev", "Eli", "Fay", "Gus", "Hana", "Ivan", "June", "Kai", "Lena", "Milo", "Nora" };
		var lastNames = new[] { "Lee", "Park", "Diaz", "Khan", "Rossi", "Novak", "Silva", "Meyer", "Sato", "Ford", "Hale", "Cruz", "Reid", "Wolfe" };
		var cities = new[] { "Austin", "Berlin", "Calgary", "Dublin", "Osaka", "Porto", "Seattle", "Leeds" };

		for (var i = 0; i < firstNames.Length; i++) {
			var customer = $"{firstNames[i]} {lastNames[i]}";

			Add(db, "Customers",
				("name", customer),
				("email", $"{firstNames[i].ToLowerInvariant()}.{lastNames[i].ToLowerInvariant()}@example.com"),
				("city", cities[random.Next(cities.Length)]),
				("joined", Day(random, 2023, 600)),
				("vip", random.Next(5) == 0));
		}

		var products = new (string Name, string Category, double Price)[] {
			("Desk lamp", "Home", 24.9), ("Standing desk", "Office", 389), ("Ergonomic chair", "Office", 249.5),
			("Notebook (5 pack)", "Stationery", 12.75), ("Fountain pen", "Stationery", 38), ("Monitor arm", "Office", 79),
			("USB-C hub", "Electronics", 45.5), ("Mechanical keyboard", "Electronics", 119), ("Webcam", "Electronics", 64.99),
			("Bookshelf", "Home", 135), ("Wall clock", "Home", 29.9), ("Whiteboard", "Office", 58),
			("Sticky notes", "Stationery", 4.2), ("Headphones", "Electronics", 159), ("Plant pot set", "Home", 33), ("Desk mat", "Office", 27.5)
		};

		foreach (var (product, category, price) in products) {
			Add(db, "Products",
				("name", product),
				("category", category),
				("price", price),
				("in_stock", random.Next(6) != 0),
				("supplier_id", (long)random.Next(1, suppliers.Length + 1)));
		}

		var statuses = new[] { "open", "shipped", "delivered", "delivered", "delivered", "cancelled" };
		var orderCount = 36;

		for (var i = 0; i < orderCount; i++) {
			var order = Add(db, "Orders",
				("customer_id", (long)random.Next(1, firstNames.Length + 1)),
				("ordered", Day(random, 2025, 300)),
				("status", statuses[random.Next(statuses.Length)]));

			var picked = new HashSet<int>();

			for (var line = random.Next(1, 4); line > 0; line--) {
				var product = random.Next(1, products.Length + 1);

				if (picked.Add(product)) {
					Add(db, "OrderItems", ("order_id", order), ("product_id", (long)product), ("quantity", random.Next(1, 6)));
				}
			}
		}

		db.Table("Products")!.Display = "name";
		return db;
	}

	private static string Day(Random random, int year, int spread) {
		return new DateTime(year, 1, 1).AddDays(random.Next(spread)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
	}

	private static long Add(DbDatabase db, string table, params (string Column, object? Value)[] values) {
		return DbEngine.AddRow(db, table, values.ToDictionary(pair => pair.Column, pair => pair.Value)).Id;
	}
}
