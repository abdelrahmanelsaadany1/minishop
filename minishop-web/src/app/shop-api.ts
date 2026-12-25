import { Injectable, inject } from '@angular/core';
import { HttpClient, HttpErrorResponse, HttpResponse } from '@angular/common/http';
import { Observable, firstValueFrom } from 'rxjs';

// The browser talks ONLY to the gateway. The gateway decides which service answers.
export const API_URL = 'http://localhost:5000/api';

export interface Product {
  id: number;
  name: string;
  price: number;
}

export interface Order {
  id: number;
  productId: number;
  productName: string;
  unitPrice: number;
  quantity: number;
  total: number;
  currency: string;
  status: 'Pending' | 'AwaitingPayment' | 'Paid' | 'PaymentFailed';
  trackId: string | null;
  createdAt: string;
}

/** What every call returns: data OR a friendly error, plus the debug headers. */
export interface ApiResult<T> {
  data?: T;
  error?: string;
  httpStatus: number;
  trackId?: string;
  instance?: string;
}

@Injectable({ providedIn: 'root' })
export class ShopApi {
  private readonly http = inject(HttpClient);

  getProducts() {
    return this.call<Product[]>(this.http.get<Product[]>(`${API_URL}/products`, { observe: 'response' }));
  }

  getOrders() {
    return this.call<Order[]>(this.http.get<Order[]>(`${API_URL}/orders`, { observe: 'response' }));
  }

  createOrder(productId: number, quantity: number) {
    return this.call<Order>(this.http.post<Order>(`${API_URL}/orders`, { productId, quantity }, { observe: 'response' }));
  }

  private async call<T>(request: Observable<HttpResponse<T>>): Promise<ApiResult<T>> {
    try {
      const response: HttpResponse<T> = await firstValueFrom(request);
      return {
        data: response.body as T,
        httpStatus: response.status,
        trackId: response.headers.get('X-Track-Id') ?? undefined,
        instance: response.headers.get('X-Instance') ?? undefined,
      };
    } catch (e) {
      const err = e as HttpErrorResponse;
      return {
        error: this.friendly(err),
        httpStatus: err.status,
        trackId: err.headers?.get('X-Track-Id') ?? err.error?.trackId ?? undefined,
      };
    }
  }

  // Turn the backend errors (400 / 404 / 429 / 503 / 500) into short, kind sentences.
  private friendly(err: HttpErrorResponse): string {
    switch (err.status) {
      case 0:
        return 'Cannot reach the shop. Is the gateway running on port 5000?';
      case 400:
        return err.error?.detail ?? 'Something is wrong with your request.';
      case 404:
        return err.error?.detail ?? 'We could not find that.';
      case 429: {
        const wait = err.headers?.get('Retry-After');
        return `Too many clicks! Please wait ${wait ? wait + ' seconds' : 'a few seconds'} and try again.`;
      }
      case 502:
      case 503:
        return err.error?.title ?? 'A shop service is resting. Please try again in a moment.';
      default:
        return 'Something went wrong on our side. Send us the Track ID below.';
    }
  }
}
