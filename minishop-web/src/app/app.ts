import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { CurrencyPipe, DatePipe } from '@angular/common';
import { Order, Product, ShopApi } from './shop-api';

// A small picture for each product (the Catalog service only knows names and prices).
const ART: Record<string, { icon: string; a: string; b: string }> = {
  Laptop: { icon: '💻', a: '#6366f1', b: '#a78bfa' },
  Phone: { icon: '📱', a: '#0ea5e9', b: '#67e8f9' },
  Headphones: { icon: '🎧', a: '#ec4899', b: '#f9a8d4' },
  Keyboard: { icon: '⌨️', a: '#10b981', b: '#6ee7b7' },
  Mouse: { icon: '🖱️', a: '#f59e0b', b: '#fcd34d' },
};
const DEFAULT_ART = { icon: '🛍️', a: '#64748b', b: '#cbd5e1' };

const STATUS_TEXT: Record<Order['status'], string> = {
  Paid: 'Paid',
  PaymentFailed: 'Card declined',
  AwaitingPayment: 'Waiting for payment',
  Pending: 'Pending',
};

@Component({
  selector: 'app-root',
  imports: [CurrencyPipe, DatePipe],
  templateUrl: './app.html',
  styleUrl: './app.css',
})
export class App implements OnInit {
  private readonly api = inject(ShopApi);

  protected readonly products = signal<Product[]>([]);
  protected readonly orders = signal<Order[]>([]);
  protected readonly loading = signal(true);
  protected readonly buyingId = signal<number | null>(null);
  protected readonly error = signal<string | null>(null);
  protected readonly quantities = signal<Record<number, number>>({});

  // The last thing the backend told us (shows load balancing and TrackId in action).
  protected readonly lastOrder = signal<Order | null>(null);
  protected readonly lastTrackId = signal<string | null>(null);
  protected readonly lastInstance = signal<string | null>(null);

  protected readonly paidTotal = computed(() =>
    this.orders().filter((o) => o.status === 'Paid').reduce((sum, o) => sum + o.total, 0));

  async ngOnInit() {
    await Promise.all([this.loadProducts(), this.loadOrders()]);
    this.loading.set(false);
  }

  art(p: Product) {
    return ART[p.name] ?? DEFAULT_ART;
  }

  statusText(o: Order) {
    return STATUS_TEXT[o.status];
  }

  qty(p: Product) {
    return this.quantities()[p.id] ?? 1;
  }

  change(p: Product, delta: number) {
    const next = Math.min(10, Math.max(1, this.qty(p) + delta));
    this.quantities.update((q) => ({ ...q, [p.id]: next }));
  }

  async buy(p: Product) {
    this.error.set(null);
    this.buyingId.set(p.id);

    const result = await this.api.createOrder(p.id, this.qty(p));

    this.lastTrackId.set(result.trackId ?? null);
    if (result.error) {
      this.lastOrder.set(null);
      this.error.set(result.error);
    } else {
      this.lastOrder.set(result.data!);
      await this.loadOrders();
    }
    this.buyingId.set(null);
  }

  dismiss() {
    this.lastOrder.set(null);
    this.error.set(null);
  }

  private async loadProducts() {
    const result = await this.api.getProducts();
    if (result.error) this.error.set(result.error);
    else {
      this.products.set(result.data!);
      this.lastInstance.set(result.instance ?? null);
    }
  }

  private async loadOrders() {
    const result = await this.api.getOrders();
    if (!result.error) this.orders.set(result.data!.slice(0, 5));
  }
}
