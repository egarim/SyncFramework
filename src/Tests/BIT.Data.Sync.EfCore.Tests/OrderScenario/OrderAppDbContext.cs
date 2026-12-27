using BIT.EfCore.Sync;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;

namespace BIT.Data.Sync.EfCore.Tests.OrderScenario
{
    public class Customer
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; }
        public string Phone { get; set; }
    }

    public class Order
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        /// <summary>Device prefix plus sequence, so two offline phones never create the same number.</summary>
        public string Number { get; set; }
        public string Status { get; set; }
        public Guid? CustomerId { get; set; }
        public Customer Customer { get; set; }
        public List<OrderLine> Lines { get; set; } = new List<OrderLine>();
    }

    public class OrderLine
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid OrderId { get; set; }
        public string Product { get; set; }
        public int Quantity { get; set; }
    }

    /// <summary>Stock is synced as movements, never as a total, so two offline sales add up.</summary>
    public class StockMovement
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Product { get; set; }
        public int Quantity { get; set; }
    }

    public enum SampleKind { First, Second }

    /// <summary>One column of each kind, to compare how databases store them.</summary>
    public class Sample
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public bool Flag { get; set; }
        public short Small { get; set; }
        public int Number { get; set; }
        public int? OptionalNumber { get; set; }
        public long Big { get; set; }
        public decimal Money { get; set; }
        public double Ratio { get; set; }
        public Guid? Reference { get; set; }
        public DateTime When { get; set; }
        public SampleKind Kind { get; set; }
        public string Text { get; set; }
        public byte[] Data { get; set; }
    }

    /// <summary>
    /// The database of the order app, the same on the office client and on every phone. Ids are created on the device.
    /// </summary>
    public class OrderAppDbContext : SyncFrameworkDbContext
    {
        public OrderAppDbContext(DbContextOptions options, IServiceProvider serviceProvider) : base(options, serviceProvider)
        {
        }

        public DbSet<Customer> Customers { get; set; }
        public DbSet<Order> Orders { get; set; }
        public DbSet<OrderLine> OrderLines { get; set; }
        public DbSet<StockMovement> StockMovements { get; set; }
        public DbSet<Sample> Samples { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>().Property(c => c.Id).ValueGeneratedNever();
            modelBuilder.Entity<Order>().Property(o => o.Id).ValueGeneratedNever();
            modelBuilder.Entity<Order>().HasOne(o => o.Customer).WithMany().HasForeignKey(o => o.CustomerId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<OrderLine>().Property(l => l.Id).ValueGeneratedNever();
            modelBuilder.Entity<StockMovement>().Property(s => s.Id).ValueGeneratedNever();
            modelBuilder.Entity<Sample>().Property(s => s.Id).ValueGeneratedNever();
            modelBuilder.Entity<Sample>().Property(s => s.Money).HasPrecision(18, 2);
        }
    }
}
